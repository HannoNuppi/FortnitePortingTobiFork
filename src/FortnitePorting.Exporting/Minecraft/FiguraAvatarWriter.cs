using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace FortnitePorting.Exporting.Minecraft;

/// <summary>
/// Creates local Figura avatars from Blockbench Generic Model projects.
/// Texture payloads are streamed from temporary PNG files into the avatar ZIP
/// so high-resolution texture sets do not have to remain resident in memory.
/// </summary>
public static class FiguraAvatarWriter
{
    private const long MaximumUncompressedAvatarBytes = 1L << 30;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false
    };

    private static readonly byte[] AvatarScript =
        "vanilla_model.PLAYER:setVisible(false)\n"u8.ToArray();

    private static readonly HashSet<string> SupportedParentTypes = new(StringComparer.Ordinal)
    {
        "Head",
        "Body",
        "RightArm",
        "LeftArm",
        "RightLeg",
        "LeftLeg",
        "SkinMesh"
    };

    public sealed record MeshFace(
        IReadOnlyList<int> VertexIndices,
        IReadOnlyList<Vector2> Uvs,
        int TextureIndex = 0);

    public sealed record MeshPart(
        string Name,
        string ParentType,
        IReadOnlyList<Vector3> Vertices,
        IReadOnlyList<MeshFace> Faces,
        IReadOnlyList<float[]>? RuntimeVertexWeights = null);

    /// <summary>
    /// A lossless PNG texture stored as a separate file inside the avatar ZIP.
    /// RelativePath is relative to models/fortnite_outfit.bbmodel.
    /// </summary>
    public sealed record TextureAsset(
        string Name,
        string EntryPath,
        string RelativePath,
        int Width,
        int Height,
        int UvWidth,
        int UvHeight,
        string FilePath);

    /// <summary>
    /// Builds a Blockbench 5.0 Generic Model project using the v5 groups/outliner
    /// layout understood by Figura 0.1.6 and later.
    /// </summary>
    public static byte[] BuildBlockbenchModel(
        string modelName,
        IReadOnlyList<TextureAsset> textures,
        IReadOnlyCollection<MeshPart> parts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelName);
        ArgumentNullException.ThrowIfNull(textures);
        ArgumentNullException.ThrowIfNull(parts);

        if (textures.Count == 0)
            throw new InvalidDataException("A Figura model must contain at least one texture.");

        if (parts.Count == 0)
            throw new InvalidDataException("A Figura model must contain at least one mesh part.");

        var textureEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var textureModels = new List<object>(textures.Count);

        for (var index = 0; index < textures.Count; index++)
        {
            var texture = textures[index];
            ValidateTexture(texture);

            if (!textureEntries.Add(texture.EntryPath))
                throw new InvalidDataException($"Duplicate Figura texture archive path '{texture.EntryPath}'.");

            textureModels.Add(new
            {
                uuid = NewUuid(),
                name = texture.Name,
                id = index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                relative_path = texture.RelativePath,
                folder = "",
                @namespace = "",
                width = texture.Width,
                height = texture.Height,
                uv_width = texture.UvWidth,
                uv_height = texture.UvHeight,
                visible = true,
                saved = true,
                @internal = false
            });
        }

        foreach (var part in parts)
            ValidatePart(part, textures.Count);

        var partsByParent = parts
            .GroupBy(part => part.ParentType, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var groupedParts = SupportedParentTypes
            .OrderBy(ParentTypeOrder)
            .Select(parentType => new
            {
                Key = parentType,
                Parts = partsByParent.TryGetValue(parentType, out var selectedParts)
                    ? selectedParts
                    : Array.Empty<MeshPart>()
            })
            .ToArray();

        var elements = new List<object>();
        var groups = new List<object>();
        var outliner = new List<object>();

        foreach (var parentGroup in groupedParts)
        {
            var parentUuid = NewUuid();
            var elementIds = new List<string>();

            foreach (var part in parentGroup.Parts)
            {
                var elementUuid = NewUuid();
                elementIds.Add(elementUuid);
                elements.Add(CreateMeshElement(part, elementUuid));
            }

            groups.Add(new
            {
                name = parentGroup.Key,
                uuid = parentUuid,
                origin = ParentTypeOrigin(parentGroup.Key),
                rotation = parentGroup.Key == "SkinMesh"
                    ? new[] { 0f, 180f, 0f }
                    : new[] { 0f, 0f, 0f },
                shade = true,
                visibility = true,
                export = true
            });

            // Blockbench 5.0 stores hierarchy separately from group metadata.
            outliner.Add(new
            {
                uuid = parentUuid,
                isOpen = true,
                children = elementIds
            });
        }

        var model = new
        {
            meta = new
            {
                format_version = "5.0",
                model_format = "free",
                box_uv = false
            },
            name = modelName,
            resolution = new
            {
                width = 16,
                height = 16
            },
            elements,
            groups,
            outliner,
            textures = textureModels
        };

        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(model, JsonOptions);
    }

    /// <summary>
    /// Creates a Figura avatar ZIP. Texture PNGs are copied as streams.
    /// The uncompressed payload is capped at 1 GiB for predictable local use.
    /// </summary>

    /// <summary>
    /// Builds the Lua runtime skinning script. Mesh vertices remain in the original
    /// assembled bind pose; six Figura player-part matrices deform them every render.
    /// </summary>
    public static byte[] BuildRuntimeSkinningScript(
        IReadOnlyCollection<MeshPart> parts,
        IReadOnlyList<TextureAsset> textures)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(textures);

        var runtimeParts = parts.Where(part => part.RuntimeVertexWeights is not null).ToArray();
        if (runtimeParts.Length == 0)
            return AvatarScript;

        var builder = new StringBuilder(AvatarScript.Length + 256_000);
        builder.AppendLine("vanilla_model.PLAYER:setVisible(false)");
        builder.AppendLine();
        builder.AppendLine("local PARENT_TYPES = {\"Body\", \"Head\", \"RightArm\", \"LeftArm\", \"RightLeg\", \"LeftLeg\"}");
        builder.AppendLine("local SKIN_DATA = {");

        foreach (var part in runtimeParts)
        {
            var vertexWeights = part.RuntimeVertexWeights!;
            if (vertexWeights.Count != part.Vertices.Count)
                throw new InvalidDataException(
                    $"Runtime skin weights for '{part.Name}' do not match its vertex count.");

            var weightsBytes = new byte[checked(vertexWeights.Count * 6)];
            for (var vertexIndex = 0; vertexIndex < vertexWeights.Count; vertexIndex++)
                QuantizeWeights(vertexWeights[vertexIndex], weightsBytes.AsSpan(vertexIndex * 6, 6));

            var cornerStreams = new Dictionary<int, MemoryStream>();
            foreach (var face in part.Faces)
            {
                if (face.VertexIndices.Count != 3)
                    throw new InvalidDataException(
                        $"Runtime-skinned mesh '{part.Name}' must contain triangles only.");

                if (!cornerStreams.TryGetValue(face.TextureIndex, out var stream))
                {
                    stream = new MemoryStream();
                    cornerStreams.Add(face.TextureIndex, stream);
                }

                foreach (var vertexIndex in face.VertexIndices)
                    WriteInt32(stream, vertexIndex);

                // Figura expands each triangle to four mutable Vertex objects.
                // Its fourth object duplicates the last triangle corner.
                WriteInt32(stream, face.VertexIndices[2]);
            }

            builder.AppendLine("  {");
            builder.Append("    name = ").Append(LuaString(part.Name)).AppendLine(",");
            builder.Append("    weights = ").Append(LuaString(Convert.ToBase64String(weightsBytes))).AppendLine(",");
            builder.AppendLine("    corners = {");

            foreach (var entry in cornerStreams.OrderBy(item => item.Key))
            {
                if (entry.Key < 0 || entry.Key >= textures.Count)
                    throw new InvalidDataException(
                        $"Runtime-skinned mesh '{part.Name}' references missing texture {entry.Key}.");

                builder.Append("      [")
                    .Append(LuaString(textures[entry.Key].Name))
                    .Append("] = ")
                    .Append(LuaString(Convert.ToBase64String(entry.Value.ToArray())))
                    .AppendLine(",");
            }

            builder.AppendLine("    }");
            builder.AppendLine("  },");
            foreach (var stream in cornerStreams.Values)
                stream.Dispose();
        }

        builder.AppendLine("}");
        builder.AppendLine();
        builder.Append(RuntimeSkinningLua);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static void QuantizeWeights(float[] weights, Span<byte> destination)
    {
        if (weights is null || weights.Length != 6)
            throw new InvalidDataException("A runtime skin weight row must contain six values.");

        Span<float> fractions = stackalloc float[6];
        var sum = 0;
        var strongest = 0;
        var strongestWeight = float.NegativeInfinity;

        for (var index = 0; index < 6; index++)
        {
            var value = float.IsFinite(weights[index]) ? Math.Clamp(weights[index], 0f, 1f) : 0f;
            if (value > strongestWeight)
            {
                strongestWeight = value;
                strongest = index;
            }

            var scaled = value * 255f;
            var floor = (int)MathF.Floor(scaled);
            destination[index] = (byte)Math.Clamp(floor, 0, 255);
            fractions[index] = scaled - floor;
            sum += destination[index];
        }

        if (sum == 0)
        {
            destination.Clear();
            destination[0] = 255;
            return;
        }

        var remainder = 255 - sum;
        while (remainder > 0)
        {
            var best = 0;
            for (var index = 1; index < 6; index++)
                if (fractions[index] > fractions[best])
                    best = index;

            if (destination[best] < 255)
                destination[best]++;
            fractions[best] = -1f;
            remainder--;
        }

        while (remainder < 0)
        {
            var best = strongest;
            for (var index = 0; index < 6; index++)
                if (destination[index] > 0 &&
                    (destination[best] == 0 || destination[index] > destination[best]))
                    best = index;

            destination[best]--;
            remainder++;
        }
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static string LuaString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
                     .Replace("\"", "\\\"", StringComparison.Ordinal)
                     .Replace("\r", "\\r", StringComparison.Ordinal)
                     .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";

    private const string RuntimeSkinningLua = """
local function decode64(source)
    local alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    local lookup = {}
    for i = 1, #alphabet do
        lookup[string.byte(alphabet, i)] = i - 1
    end

    local output = {}
    local index = 1
    while index <= #source do
        local c1 = lookup[string.byte(source, index)] or 0
        local c2 = lookup[string.byte(source, index + 1)] or 0
        local c3Byte = string.byte(source, index + 2)
        local c4Byte = string.byte(source, index + 3)
        local c3 = c3Byte == 61 and 0 or (lookup[c3Byte] or 0)
        local c4 = c4Byte == 61 and 0 or (lookup[c4Byte] or 0)

        local packed = c1 * 262144 + c2 * 4096 + c3 * 64 + c4
        output[#output + 1] = math.floor(packed / 65536) % 256
        if c3Byte ~= nil and c3Byte ~= 61 then
            output[#output + 1] = math.floor(packed / 256) % 256
        end
        if c4Byte ~= nil and c4Byte ~= 61 then
            output[#output + 1] = packed % 256
        end
        index = index + 4
    end
    return output
end

local function readU32LE(bytes, index)
    return bytes[index] +
        bytes[index + 1] * 256 +
        bytes[index + 2] * 65536 +
        bytes[index + 3] * 16777216
end

local function initializeSkinning()
    local anchors = {}
    local bindMatrices = {}
    local bindInverseMatrices = {}

    for index, name in ipairs(PARENT_TYPES) do
        local part = models[name]
        if part == nil then
            error("Fortnite Figura runtime skinning: missing Figura group '" .. name .. "'")
        end

        anchors[index] = part
        bindMatrices[index] = part:getPositionMatrix():copy()
        bindInverseMatrices[index] = bindMatrices[index]:copy()
        bindInverseMatrices[index]:invert()
    end

    local skinRootBindMatrix = skinRoot:partToWorldMatrix():copy()
    local meshes = {}

    for _, record in ipairs(SKIN_DATA) do
        local part = skinRoot[record.name]
        if part == nil then
            error("Fortnite Figura runtime skinning: missing mesh '" .. record.name .. "' under Body")
        end

        local allVertices = part:getAllVertices()
        local weightBytes = decode64(record.weights)
        if #weightBytes % 6 ~= 0 then
            error("Fortnite Figura runtime skinning: malformed joint weights for '" .. record.name .. "'")
        end

        local weights = {}
        local vertexCount = #weightBytes / 6
        for vertexIndex = 1, vertexCount do
            local offset = (vertexIndex - 1) * 6
            local row = {}
            for anchorIndex = 1, 6 do
                row[anchorIndex] = weightBytes[offset + anchorIndex] / 255
            end
            weights[vertexIndex] = row
        end

        local basePositions = {}
        local vertexRefs = {}
        local textureLists = {}

        for textureName, encodedIndices in pairs(record.corners) do
            local vertices = allVertices[textureName]
            if vertices == nil then
                error("Fortnite Figura runtime skinning: missing texture vertex list '" .. textureName .. "'")
            end

            local indexBytes = decode64(encodedIndices)
            if #indexBytes ~= #vertices * 4 then
                error("Fortnite Figura runtime skinning: vertex/weight order mismatch for '" .. record.name .. "'")
            end

            textureLists[textureName] = vertices
            for cornerIndex = 1, #vertices do
                local sourceIndex = readU32LE(indexBytes, (cornerIndex - 1) * 4 + 1) + 1
                if sourceIndex > vertexCount then
                    error("Fortnite Figura runtime skinning: source vertex index is out of range")
                end

                if basePositions[sourceIndex] == nil then
                    local position = vertices[cornerIndex]:getPos()
                    basePositions[sourceIndex] = {position.x, position.y, position.z}
                end

                local references = vertexRefs[sourceIndex]
                if references == nil then
                    references = {}
                    vertexRefs[sourceIndex] = references
                end
                references[#references + 1] = vertices[cornerIndex]
            end
        end

        meshes[#meshes + 1] = {
            name = record.name,
            weights = weights,
            basePositions = basePositions,
            vertexRefs = vertexRefs,
            textureLists = textureLists
        }
    end

    return anchors, bindMatrices, bindInverseMatrices, bodyBindMatrix, meshes
end

local initialized = false
local anchors
local bindMatrices
local bindInverseMatrices
local bodyBindMatrix
local meshes

local function updateSkinnedMeshes()
    if not initialized then
        anchors, bindMatrices, bindInverseMatrices, bodyBindMatrix, meshes = initializeSkinning()
        initialized = true
        return
    end

    local currentMatrices = {}
    for index = 1, 6 do
        currentMatrices[index] = anchors[index]:getPositionMatrix()
    end

    local bodyMatrix = anchors[1]:getPositionMatrix()
    local bodyInverse = bodyMatrix:copy()
    bodyInverse:invert()

    for _, mesh in ipairs(meshes) do
        local deformed = {}

        for sourceIndex, basePosition in pairs(mesh.basePositions) do
            local originalWorld = skinRootBindMatrix:apply(
                basePosition[1], basePosition[2], basePosition[3])

            local weights = mesh.weights[sourceIndex]
            local resultX, resultY, resultZ = 0, 0, 0
            local totalWeight = 0

            for anchorIndex = 1, 6 do
                local weight = weights[anchorIndex]
                if weight > 0 then
                    local localPosition = bindInverseMatrices[anchorIndex]:apply(
                        originalWorld.x, originalWorld.y, originalWorld.z)
                    local worldPosition = currentMatrices[anchorIndex]:apply(
                        localPosition.x, localPosition.y, localPosition.z)

                    resultX = resultX + worldPosition.x * weight
                    resultY = resultY + worldPosition.y * weight
                    resultZ = resultZ + worldPosition.z * weight
                    totalWeight = totalWeight + weight
                end
            end

            if totalWeight <= 0 then
                resultX, resultY, resultZ = originalWorld.x, originalWorld.y, originalWorld.z
            elseif math.abs(totalWeight - 1) > 0.0001 then
                resultX, resultY, resultZ =
                    resultX / totalWeight, resultY / totalWeight, resultZ / totalWeight
            end

            local rootLocal = skinRootInverse:apply(resultX, resultY, resultZ)
            deformed[sourceIndex] = {rootLocal.x, rootLocal.y, rootLocal.z}
        end

        for sourceIndex, references in pairs(mesh.vertexRefs) do
            local position = deformed[sourceIndex]
            for _, vertex in ipairs(references) do
                vertex:setPos(position[1], position[2], position[3])
            end
        end

        -- Figura expands each triangle to four vertices (the last corner is
        -- duplicated). Recompute flat triangle normals after the weighted deformation.
        for _, vertices in pairs(mesh.textureLists) do
            for first = 1, #vertices, 4 do
                local a = vertices[first]:getPos()
                local b = vertices[first + 1]:getPos()
                local c = vertices[first + 2]:getPos()

                local abx, aby, abz = b.x - a.x, b.y - a.y, b.z - a.z
                local acx, acy, acz = c.x - a.x, c.y - a.y, c.z - a.z
                local nx = aby * acz - abz * acy
                local ny = abz * acx - abx * acz
                local nz = abx * acy - aby * acx
                local length = math.sqrt(nx * nx + ny * ny + nz * nz)

                if length > 0.000001 then
                    nx, ny, nz = nx / length, ny / length, nz / length
                else
                    nx, ny, nz = 0, 1, 0
                end

                vertices[first]:setNormal(nx, ny, nz)
                vertices[first + 1]:setNormal(nx, ny, nz)
                vertices[first + 2]:setNormal(nx, ny, nz)
                vertices[first + 3]:setNormal(nx, ny, nz)
            end
        end
    end
end

-- The SkinMesh group is ordered after all six empty player-joint driver groups.
-- Its mid-render callback runs after those parts have calculated their current matrices
-- and before its own vertices are submitted to Figura's renderer.
models.SkinMesh:setMidRender(updateSkinnedMeshes)
""";


    /// <summary>
    /// Builds the Lua runtime skinning script. Mesh vertices remain in their
    /// assembled Run-32-style bind pose; six Figura player-part matrices deform
    /// them during rendering using the original Fortnite per-vertex influences.
    /// </summary>
    public static byte[] BuildRuntimeSkinningScript(
        IReadOnlyCollection<MeshPart> parts,
        IReadOnlyList<TextureAsset> textures)
    {
        ArgumentNullException.ThrowIfNull(parts);
        ArgumentNullException.ThrowIfNull(textures);

        var runtimeParts = parts.Where(part => part.RuntimeVertexWeights is not null).ToArray();
        if (runtimeParts.Length == 0)
            return AvatarScript;

        var builder = new StringBuilder(AvatarScript.Length + 256_000);
        builder.AppendLine("vanilla_model.PLAYER:setVisible(false)");
        builder.AppendLine();
        builder.AppendLine("local PARENT_TYPES = {\"Body\", \"Head\", \"RightArm\", \"LeftArm\", \"RightLeg\", \"LeftLeg\"}");
        builder.AppendLine("local SKIN_DATA = {");

        foreach (var part in runtimeParts)
        {
            var vertexWeights = part.RuntimeVertexWeights!;
            if (vertexWeights.Count != part.Vertices.Count)
                throw new InvalidDataException(
                    $"Runtime skin weights for '{part.Name}' do not match its vertex count.");

            var weightsBytes = new byte[checked(vertexWeights.Count * 6)];
            for (var vertexIndex = 0; vertexIndex < vertexWeights.Count; vertexIndex++)
                QuantizeWeights(vertexWeights[vertexIndex], weightsBytes.AsSpan(vertexIndex * 6, 6));

            var cornerStreams = new Dictionary<int, MemoryStream>();
            foreach (var face in part.Faces)
            {
                if (face.VertexIndices.Count != 3)
                    throw new InvalidDataException(
                        $"Runtime-skinned mesh '{part.Name}' must contain triangles only.");

                if (!cornerStreams.TryGetValue(face.TextureIndex, out var stream))
                {
                    stream = new MemoryStream();
                    cornerStreams.Add(face.TextureIndex, stream);
                }

                foreach (var vertexIndex in face.VertexIndices)
                    WriteInt32(stream, vertexIndex);

                // Figura expands each triangle to four mutable Vertex objects.
                // Its fourth object duplicates the last triangle corner.
                WriteInt32(stream, face.VertexIndices[2]);
            }

            builder.AppendLine("  {");
            builder.Append("    name = ").Append(LuaString(part.Name)).AppendLine(",");
            builder.Append("    weights = ").Append(LuaString(Convert.ToBase64String(weightsBytes))).AppendLine(",");
            builder.AppendLine("    corners = {");

            foreach (var entry in cornerStreams.OrderBy(item => item.Key))
            {
                if (entry.Key < 0 || entry.Key >= textures.Count)
                    throw new InvalidDataException(
                        $"Runtime-skinned mesh '{part.Name}' references missing texture {entry.Key}.");

                builder.Append("      [")
                    .Append(LuaString(textures[entry.Key].Name))
                    .Append("] = ")
                    .Append(LuaString(Convert.ToBase64String(entry.Value.ToArray())))
                    .AppendLine(",");
            }

            builder.AppendLine("    }");
            builder.AppendLine("  },");
            foreach (var stream in cornerStreams.Values)
                stream.Dispose();
        }

        builder.AppendLine("}");
        builder.AppendLine();
        builder.Append(RuntimeSkinningLua);
        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static void QuantizeWeights(float[] weights, Span<byte> destination)
    {
        if (weights is null || weights.Length != 6)
            throw new InvalidDataException("A runtime skin weight row must contain six values.");

        Span<float> fractions = stackalloc float[6];
        var sum = 0;
        var strongest = 0;
        var strongestWeight = float.NegativeInfinity;

        for (var index = 0; index < 6; index++)
        {
            var value = float.IsFinite(weights[index]) ? Math.Clamp(weights[index], 0f, 1f) : 0f;
            if (value > strongestWeight)
            {
                strongestWeight = value;
                strongest = index;
            }

            var scaled = value * 255f;
            var floor = (int)MathF.Floor(scaled);
            destination[index] = (byte)Math.Clamp(floor, 0, 255);
            fractions[index] = scaled - floor;
            sum += destination[index];
        }

        if (sum == 0)
        {
            destination.Clear();
            destination[0] = 255;
            return;
        }

        var remainder = 255 - sum;
        if (remainder > 0)
        {
            while (remainder > 0)
            {
                var best = 0;
                for (var index = 1; index < 6; index++)
                    if (fractions[index] > fractions[best])
                        best = index;

                if (destination[best] < 255)
                    destination[best]++;
                fractions[best] = -1f;
                remainder--;
            }
        }
        else
        {
            while (remainder < 0)
            {
                var best = strongest;
                for (var index = 0; index < 6; index++)
                    if (destination[index] > 0 &&
                        (destination[best] == 0 || destination[index] > destination[best]))
                        best = index;

                destination[best]--;
                remainder++;
            }
        }
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static string LuaString(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal)
                     .Replace("\"", "\\\"", StringComparison.Ordinal)
                     .Replace("\r", "\\r", StringComparison.Ordinal)
                     .Replace("\n", "\\n", StringComparison.Ordinal) + "\"";

    private const string RuntimeSkinningLua = """local function decode64(source)
    local alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/"
    local lookup = {}
    for i = 1, #alphabet do
        lookup[string.byte(alphabet, i)] = i - 1
    end

    local output = {}
    local index = 1
    while index <= #source do
        local c1 = lookup[string.byte(source, index)] or 0
        local c2 = lookup[string.byte(source, index + 1)] or 0
        local c3Byte = string.byte(source, index + 2)
        local c4Byte = string.byte(source, index + 3)
        local c3 = (c3Byte ~= nil and c3Byte ~= 61) and (lookup[c3Byte] or 0) or 0
        local c4 = (c4Byte ~= nil and c4Byte ~= 61) and (lookup[c4Byte] or 0) or 0

        local packed = c1 * 262144 + c2 * 4096 + c3 * 64 + c4
        output[#output + 1] = math.floor(packed / 65536) % 256
        if c3Byte ~= nil and c3Byte ~= 61 then
            output[#output + 1] = math.floor(packed / 256) % 256
        end
        if c4Byte ~= nil and c4Byte ~= 61 then
            output[#output + 1] = packed % 256
        end
        index = index + 4
    end
    return output
end

local function readU32LE(bytes, index)
    return bytes[index] +
        bytes[index + 1] * 256 +
        bytes[index + 2] * 65536 +
        bytes[index + 3] * 16777216
end

local function initializeSkinning()
    local skinRoot = models.SkinMesh
    if skinRoot == nil then
        error("Fortnite Figura runtime skinning: missing SkinMesh root group")
    end

    local anchors = {}
    local bindInverseMatrices = {}

    for index, name in ipairs(PARENT_TYPES) do
        local part = models[name]
        if part == nil then
            error("Fortnite Figura runtime skinning: missing Figura group '" .. name .. "'")
        end

        anchors[index] = part
        local bindMatrix = part:partToWorldMatrix():copy()
        bindInverseMatrices[index] = bindMatrix:copy()
        bindInverseMatrices[index]:invert()
    end

    local bodyBindMatrix = anchors[1]:getPositionMatrix():copy()
    local meshes = {}

    for _, record in ipairs(SKIN_DATA) do
        local part = anchors[1][record.name]
        if part == nil then
            error("Fortnite Figura runtime skinning: missing mesh '" .. record.name .. "' under Body")
        end

        local allVertices = part:getAllVertices()
        local weightBytes = decode64(record.weights)
        if #weightBytes % 6 ~= 0 then
            error("Fortnite Figura runtime skinning: malformed joint weights for '" .. record.name .. "'")
        end

        local weights = {}
        local vertexCount = #weightBytes / 6
        for vertexIndex = 1, vertexCount do
            local offset = (vertexIndex - 1) * 6
            local row = {}
            for anchorIndex = 1, 6 do
                row[anchorIndex] = weightBytes[offset + anchorIndex] / 255
            end
            weights[vertexIndex] = row
        end

        local basePositions = {}
        local vertexRefs = {}
        local textureLists = {}
        local textureSourceIndices = {}

        for textureName, encodedIndices in pairs(record.corners) do
            local vertices = allVertices[textureName]
            if vertices == nil then
                error("Fortnite Figura runtime skinning: missing texture vertex list '" .. textureName .. "'")
            end

            local indexBytes = decode64(encodedIndices)
            if #indexBytes ~= #vertices * 4 then
                error("Fortnite Figura runtime skinning: vertex/weight order mismatch for '" .. record.name .. "'")
            end

            textureLists[textureName] = vertices
            local sourceIndices = {}
            textureSourceIndices[textureName] = sourceIndices

            for cornerIndex = 1, #vertices do
                local sourceIndex = readU32LE(indexBytes, (cornerIndex - 1) * 4 + 1) + 1
                if sourceIndex > vertexCount then
                    error("Fortnite Figura runtime skinning: source vertex index is out of range")
                end
                sourceIndices[cornerIndex] = sourceIndex

                if basePositions[sourceIndex] == nil then
                    local position = vertices[cornerIndex]:getPos()
                    basePositions[sourceIndex] = {position.x, position.y, position.z}
                end

                local references = vertexRefs[sourceIndex]
                if references == nil then
                    references = {}
                    vertexRefs[sourceIndex] = references
                end
                references[#references + 1] = vertices[cornerIndex]
            end
        end

        -- Convert each vertex to each influenced joint's local bind frame once.
        local vertexInfluences = {}
        for sourceIndex, basePosition in pairs(basePositions) do
            local originalWorld = bodyBindMatrix:apply(
                basePosition[1], basePosition[2], basePosition[3])
            local row = weights[sourceIndex]
            local influences = {}

            for anchorIndex = 1, 6 do
                local weight = row[anchorIndex]
                if weight > 0 then
                    local localPosition = bindInverseMatrices[anchorIndex]:apply(
                        originalWorld.x, originalWorld.y, originalWorld.z)
                    influences[#influences + 1] = {
                        anchorIndex,
                        weight,
                        localPosition.x,
                        localPosition.y,
                        localPosition.z
                    }
                end
            end

            vertexInfluences[sourceIndex] = influences
        end

        meshes[#meshes + 1] = {
            name = record.name,
            basePositions = basePositions,
            vertexInfluences = vertexInfluences,
            vertexRefs = vertexRefs,
            textureLists = textureLists,
            textureSourceIndices = textureSourceIndices
        }
    end

    return anchors, skinRoot, skinRootBindMatrix, meshes
end

local initialized = false
local anchors
local skinRoot
local meshes

local function updateSkinnedMeshes()
    if not initialized then
        anchors, skinRoot, _, meshes = initializeSkinning()
        initialized = true
        return
    end

    local currentMatrices = {}
    for index = 1, 6 do
        currentMatrices[index] = anchors[index]:partToWorldMatrix()
    end

    local skinRootInverse = skinRoot:partToWorldMatrix():copy()
    skinRootInverse:invert()

    for _, mesh in ipairs(meshes) do
        local deformed = {}

        for sourceIndex, influences in pairs(mesh.vertexInfluences) do
            local resultX, resultY, resultZ = 0, 0, 0
            local totalWeight = 0

            for _, influence in ipairs(influences) do
                local worldPosition = currentMatrices[influence[1]]:apply(
                    influence[3], influence[4], influence[5])
                local weight = influence[2]

                resultX = resultX + worldPosition.x * weight
                resultY = resultY + worldPosition.y * weight
                resultZ = resultZ + worldPosition.z * weight
                totalWeight = totalWeight + weight
            end

            if totalWeight <= 0 then
                local basePosition = mesh.basePositions[sourceIndex]
                local originalWorld = skinRoot:partToWorldMatrix():apply(
                    basePosition[1], basePosition[2], basePosition[3])
                resultX, resultY, resultZ = originalWorld.x, originalWorld.y, originalWorld.z
            elseif math.abs(totalWeight - 1) > 0.0001 then
                resultX, resultY, resultZ =
                    resultX / totalWeight, resultY / totalWeight, resultZ / totalWeight
            end

            local bodyLocal = bodyInverse:apply(resultX, resultY, resultZ)
            deformed[sourceIndex] = {bodyLocal.x, bodyLocal.y, bodyLocal.z}
        end

        for sourceIndex, references in pairs(mesh.vertexRefs) do
            local position = deformed[sourceIndex]
            for _, vertex in ipairs(references) do
                vertex:setPos(position[1], position[2], position[3])
            end
        end

        -- Accumulate normals across source vertices that share the same index.
        local normalSums = {}
        for textureName, vertices in pairs(mesh.textureLists) do
            local sourceIndices = mesh.textureSourceIndices[textureName]
            for first = 1, #vertices, 4 do
                local a = deformed[sourceIndices[first]]
                local b = deformed[sourceIndices[first + 1]]
                local d = deformed[sourceIndices[first + 2]]

                local abx, aby, abz = b[1] - a[1], b[2] - a[2], b[3] - a[3]
                local adx, ady, adz = d[1] - a[1], d[2] - a[2], d[3] - a[3]
                local nx = aby * adz - abz * ady
                local ny = abz * adx - abx * adz
                local nz = abx * ady - aby * adx

                for corner = 0, 2 do
                    local sourceIndex = sourceIndices[first + corner]
                    local sum = normalSums[sourceIndex]
                    if sum == nil then
                        sum = {0, 0, 0}
                        normalSums[sourceIndex] = sum
                    end
                    sum[1], sum[2], sum[3] = sum[1] + nx, sum[2] + ny, sum[3] + nz
                end
            end
        end

        for sourceIndex, references in pairs(mesh.vertexRefs) do
            local normal = normalSums[sourceIndex] or {0, 1, 0}
            local length = math.sqrt(normal[1] * normal[1] + normal[2] * normal[2] + normal[3] * normal[3])
            local nx, ny, nz = 0, 1, 0
            if length > 0.000001 then
                nx, ny, nz = normal[1] / length, normal[2] / length, normal[3] / length
            end
            for _, vertex in ipairs(references) do
                vertex:setNormal(nx, ny, nz)
            end
        end
    end
end

events.RENDER:register(updateSkinnedMeshes)
""";

    public static void WriteAvatar(
        string outputPath,
        string avatarName,
        ReadOnlySpan<byte> blockbenchModel,
        IReadOnlyList<TextureAsset> textures,
        ReadOnlySpan<byte> iconPng = default,
        byte[]? diagnosticsJson = null,
        byte[]? scriptLua = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(avatarName);
        ArgumentNullException.ThrowIfNull(textures);

        if (!outputPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Figura avatars are exported as .zip files.", nameof(outputPath));

        ValidateBlockbenchModel(blockbenchModel);

        if (textures.Count == 0)
            throw new InvalidDataException("The avatar has no texture files.");

        var icon = iconPng.ToArray();
        if (icon.Length > 0)
            ValidatePng(icon, null, null);

        var scriptPayload = scriptLua is { Length: > 0 } ? scriptLua : AvatarScript;
        if (scriptPayload.Length > 16 * 1024 * 1024)
            throw new InvalidDataException("The generated Figura runtime script exceeds the 16 MiB safety limit.");

        long uncompressedBytes = blockbenchModel.Length + icon.LongLength + scriptPayload.LongLength +
                                 (diagnosticsJson?.LongLength ?? 0L);
        foreach (var texture in textures)
        {
            ValidateTexture(texture);
            uncompressedBytes = checked(uncompressedBytes + new FileInfo(texture.FilePath).Length);
        }

        if (uncompressedBytes > MaximumUncompressedAvatarBytes)
            throw new InvalidDataException(
                $"This Figura avatar exceeds the configured 1 GiB local export limit ({uncompressedBytes:N0} bytes).");

        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temporaryPath = outputPath + ".tmp";
        try
        {
            using (var file = new FileStream(temporaryPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: false))
            {
                var metadata = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    name = avatarName,
                    description = "Imported from Fortnite Porting",
                    autoScripts = new[] { "script" }
                }, JsonOptions);

                WriteEntry(archive, "avatar.json", metadata, CompressionLevel.Optimal);
                WriteEntry(archive, "models/fortnite_outfit.bbmodel", blockbenchModel, CompressionLevel.Optimal);
                WriteEntry(archive, "script.lua", scriptPayload, CompressionLevel.Optimal);

                if (diagnosticsJson is { Length: > 0 })
                {
                    using var diagnosticDocument = JsonDocument.Parse(diagnosticsJson);
                    WriteEntry(archive, "diagnostics/fortnite-rig.json", diagnosticsJson, CompressionLevel.Optimal);
                }

                foreach (var texture in textures)
                    WriteFileEntry(archive, texture.EntryPath, texture.FilePath);

                if (icon.Length > 0)
                    WriteEntry(archive, "avatar.png", icon, CompressionLevel.NoCompression);
            }

            File.Move(temporaryPath, outputPath, overwrite: true);
        }
        catch
        {
            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
            throw;
        }
    }

    private static object CreateMeshElement(MeshPart part, string elementUuid)
    {
        var vertexKeys = new string[part.Vertices.Count];
        var vertices = new Dictionary<string, float[]>(part.Vertices.Count, StringComparer.Ordinal);

        for (var index = 0; index < part.Vertices.Count; index++)
        {
            var key = "v" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            vertexKeys[index] = key;
            var point = part.Vertices[index];
            vertices.Add(key, [point.X, point.Y, point.Z]);
        }

        var faces = new Dictionary<string, object>(part.Faces.Count, StringComparer.Ordinal);
        for (var faceIndex = 0; faceIndex < part.Faces.Count; faceIndex++)
        {
            var face = part.Faces[faceIndex];
            var faceVertices = face.VertexIndices.Select(index => vertexKeys[index]).ToArray();
            var faceUvs = new Dictionary<string, float[]>(faceVertices.Length, StringComparer.Ordinal);

            for (var corner = 0; corner < faceVertices.Length; corner++)
            {
                var uv = face.Uvs[corner];
                faceUvs.Add(faceVertices[corner], [uv.X, uv.Y]);
            }

            // Figura's Blockbench parser may iterate JSON maps in lexical key order.
            // Fixed-width numeric IDs preserve the same face order used by the skinning weights.
            faces.Add("f" + faceIndex.ToString("D10", System.Globalization.CultureInfo.InvariantCulture), new
            {
                vertices = faceVertices,
                uv = faceUvs,
                texture = face.TextureIndex
            });
        }

        return new
        {
            name = part.Name,
            type = "mesh",
            uuid = elementUuid,
            origin = new[] { 0f, 0f, 0f },
            rotation = new[] { 0f, 0f, 0f },
            shading = "smooth",
            visibility = true,
            export = true,
            vertices,
            faces
        };
    }

    private static void ValidatePart(MeshPart part, int textureCount)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentException.ThrowIfNullOrWhiteSpace(part.Name);

        if (!SupportedParentTypes.Contains(part.ParentType))
            throw new InvalidDataException(
                $"Unsupported Figura parent type '{part.ParentType}'. Use Head, Body, RightArm, LeftArm, RightLeg, LeftLeg, or SkinMesh.");

        if (part.Vertices.Count == 0 || part.Faces.Count == 0)
            throw new InvalidDataException($"Mesh part '{part.Name}' contains no geometry.");

        if (part.RuntimeVertexWeights is not null)
        {
            if (part.RuntimeVertexWeights.Count != part.Vertices.Count)
                throw new InvalidDataException(
                    $"Mesh part '{part.Name}' has a runtime weight count that does not match its vertices.");

            foreach (var row in part.RuntimeVertexWeights)
            {
                if (row is null || row.Length != 6 ||
                    row.Any(weight => !float.IsFinite(weight) || weight < 0f))
                    throw new InvalidDataException(
                        $"Mesh part '{part.Name}' contains invalid six-joint runtime weights.");

                if (MathF.Abs(row.Sum() - 1f) > 0.001f)
                    throw new InvalidDataException(
                        $"Mesh part '{part.Name}' contains runtime weights that do not sum to one.");
            }

            if (part.ParentType != "SkinMesh")
                throw new InvalidDataException(
                    $"Runtime-skinned mesh '{part.Name}' must be parented to SkinMesh so its mid-render callback runs after the six joint groups.");
        }

        foreach (var vertex in part.Vertices)
        {
            if (!float.IsFinite(vertex.X) || !float.IsFinite(vertex.Y) || !float.IsFinite(vertex.Z))
                throw new InvalidDataException($"Mesh part '{part.Name}' contains a non-finite vertex.");
        }

        foreach (var face in part.Faces)
        {
            if (face.VertexIndices.Count is not (3 or 4))
                throw new InvalidDataException($"Mesh part '{part.Name}' contains a face that is not a triangle or quad.");

            if (face.Uvs.Count != face.VertexIndices.Count)
                throw new InvalidDataException($"Mesh part '{part.Name}' has a face with mismatched UV and vertex counts.");

            if (face.VertexIndices.Any(index => index < 0 || index >= part.Vertices.Count))
                throw new InvalidDataException($"Mesh part '{part.Name}' contains an out-of-range vertex index.");

            if (face.TextureIndex < 0 || face.TextureIndex >= textureCount)
                throw new InvalidDataException($"Mesh part '{part.Name}' references missing texture index {face.TextureIndex}.");

            foreach (var uv in face.Uvs)
            {
                if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y))
                    throw new InvalidDataException($"Mesh part '{part.Name}' contains a non-finite UV coordinate.");
            }
        }
    }

    private static void ValidateTexture(TextureAsset texture)
    {
        ArgumentNullException.ThrowIfNull(texture);
        ArgumentException.ThrowIfNullOrWhiteSpace(texture.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(texture.EntryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(texture.RelativePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(texture.FilePath);

        if (texture.Width <= 0 || texture.Height <= 0 || texture.UvWidth <= 0 || texture.UvHeight <= 0)
            throw new InvalidDataException($"Texture '{texture.Name}' has invalid image or UV dimensions.");

        var archivePath = texture.EntryPath.Replace('\\', '/');
        if (Path.IsPathRooted(archivePath) ||
            archivePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(segment => segment is "." or ".."))
            throw new InvalidDataException($"Texture archive path '{texture.EntryPath}' is not a safe relative path.");

        var modelPath = texture.RelativePath.Replace('\\', '/');
        if (Path.IsPathRooted(modelPath) ||
            !modelPath.StartsWith("../textures/", StringComparison.Ordinal) ||
            modelPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Skip(1).Any(segment => segment is "." or ".."))
            throw new InvalidDataException($"Texture model path '{texture.RelativePath}' must resolve from models/ to textures/.");

        if (!File.Exists(texture.FilePath))
            throw new FileNotFoundException($"Texture file for '{texture.Name}' does not exist.", texture.FilePath);

        ValidatePngFile(texture.FilePath, texture.Width, texture.Height);
    }

    private static void ValidatePngFile(string path, int expectedWidth, int expectedHeight)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Span<byte> header = stackalloc byte[24];
        if (stream.Length < header.Length)
            throw new InvalidDataException($"Texture '{path}' is not a valid PNG.");

        stream.ReadExactly(header);
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!header[..8].SequenceEqual(signature))
            throw new InvalidDataException($"Texture '{path}' is not a valid PNG.");

        var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[16..20]);
        var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(header[20..24]);
        if (width != expectedWidth || height != expectedHeight)
            throw new InvalidDataException(
                $"PNG dimensions are {width}x{height}; expected {expectedWidth}x{expectedHeight}.");
    }

    // Keep parent-type pivots aligned with the standard Figura/Blockbench player rig.
    // These are model-space coordinates in the 32-unit-tall player reference model.
    private static float[] ParentTypeOrigin(string parentType) => parentType switch
    {
        "Head" or "Body" => [0f, 24f, 0f],
        "RightArm" => [-5f, 22f, 0f],
        "LeftArm" => [5f, 22f, 0f],
        "RightLeg" => [-1.9f, 12f, 0f],
        "LeftLeg" => [1.9f, 12f, 0f],
        _ => [0f, 0f, 0f]
    };

    private static int ParentTypeOrder(string parentType) => parentType switch
    {
        "Head" => 0,
        "Body" => 1,
        "RightArm" => 2,
        "LeftArm" => 3,
        "RightLeg" => 4,
        "LeftLeg" => 5,
        "SkinMesh" => 6,
        _ => int.MaxValue
    };

    private static void ValidateBlockbenchModel(ReadOnlySpan<byte> model)
    {
        if (model.Length == 0)
            throw new InvalidDataException("The Blockbench model is empty.");

        using var document = JsonDocument.Parse(model.ToArray());
        var root = document.RootElement;

        if (!root.TryGetProperty("meta", out var meta) ||
            !meta.TryGetProperty("format_version", out var version) ||
            version.GetString() != "5.0")
            throw new InvalidDataException("The supplied model is not a Blockbench 5.0 project.");

        if (!root.TryGetProperty("elements", out var elements) || elements.GetArrayLength() == 0)
            throw new InvalidDataException("The Blockbench project contains no mesh elements.");

        if (!root.TryGetProperty("textures", out var textures) || textures.GetArrayLength() == 0)
            throw new InvalidDataException("The Blockbench project contains no registered textures.");
    }

    private static void ValidatePng(ReadOnlySpan<byte> png, int? expectedWidth, int? expectedHeight)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (png.Length < 24 || !png[..8].SequenceEqual(signature))
            throw new InvalidDataException("The avatar icon must be a valid PNG image.");

        var width = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png[16..20]);
        var height = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(png[20..24]);

        if ((expectedWidth.HasValue && width != expectedWidth.Value) ||
            (expectedHeight.HasValue && height != expectedHeight.Value))
            throw new InvalidDataException(
                $"PNG dimensions are {width}x{height}; expected {expectedWidth}x{expectedHeight}.");
    }

    private static void WriteEntry(ZipArchive archive, string name, ReadOnlySpan<byte> bytes, CompressionLevel compression)
    {
        var entry = archive.CreateEntry(name, compression);
        using var output = entry.Open();
        output.Write(bytes);
    }

    private static void WriteFileEntry(ZipArchive archive, string name, string filePath)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using var output = entry.Open();
        using var input = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, FileOptions.SequentialScan);
        input.CopyTo(output, 1024 * 1024);
    }

    private static string NewUuid() => Guid.NewGuid().ToString("D");
}
