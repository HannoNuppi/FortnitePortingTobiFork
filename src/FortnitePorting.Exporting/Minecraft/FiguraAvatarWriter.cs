using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Globalization;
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

    private const string ModelRootName = "fortnite_outfit";
    private const string RigGroupName = "FortniteRig";

    private static readonly HashSet<string> SupportedParentTypes = new(StringComparer.Ordinal)
    {
        "Head",
        "Body",
        "RightArm",
        "LeftArm",
        "RightLeg",
        "LeftLeg",
        RigGroupName
    };

    public sealed record SkinningWeight(int AnchorIndex, float Weight);

    public sealed record MeshFace(
        IReadOnlyList<int> VertexIndices,
        IReadOnlyList<Vector2> Uvs,
        int TextureIndex = 0,
        IReadOnlyList<SkinningWeight>[]? SkinningWeights = null);

    public sealed record MeshPart(
        string Name,
        string ParentType,
        IReadOnlyList<Vector3> Vertices,
        IReadOnlyList<MeshFace> Faces,
        IReadOnlyList<Vector3>? SkinningPivots = null,
        IReadOnlyList<Vector3>? SkinningBindRotations = null);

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

        var groupedParts = parts
            .GroupBy(part => part.ParentType, StringComparer.Ordinal)
            .OrderBy(group => ParentTypeOrder(group.Key))
            .ToArray();

        var elements = new List<object>();
        var groups = new List<object>();
        var outliner = new List<object>();

        foreach (var parentGroup in groupedParts)
        {
            var parentUuid = NewUuid();
            var elementIds = new List<string>();

            foreach (var part in parentGroup)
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
                rotation = new[] { 0f, 0f, 0f },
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
    public static void WriteAvatar(
        string outputPath,
        string avatarName,
        ReadOnlySpan<byte> blockbenchModel,
        IReadOnlyList<TextureAsset> textures,
        IReadOnlyCollection<MeshPart>? parts = null,
        ReadOnlySpan<byte> iconPng = default)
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

        var avatarScript = BuildAvatarScript(parts ?? Array.Empty<MeshPart>(), textures);
        long uncompressedBytes = blockbenchModel.Length + icon.LongLength + avatarScript.LongLength;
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
                WriteEntry(archive, "script.lua", avatarScript, CompressionLevel.Optimal);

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

    private static byte[] BuildAvatarScript(
        IReadOnlyCollection<MeshPart> parts,
        IReadOnlyList<TextureAsset> textures)
    {
        var builder = new StringBuilder();
        builder.AppendLine("vanilla_model.PLAYER:setVisible(false)");
        builder.AppendLine("local anchorParts = {");
        builder.AppendLine("  vanilla_model.BODY,");
        builder.AppendLine("  vanilla_model.HEAD,");
        builder.AppendLine("  vanilla_model.RIGHT_ARM,");
        builder.AppendLine("  vanilla_model.LEFT_ARM,");
        builder.AppendLine("  vanilla_model.RIGHT_LEG,");
        builder.AppendLine("  vanilla_model.LEFT_LEG");
        builder.AppendLine("}");
        builder.AppendLine("local meshSpecs = {");

        var firstPart = true;
        foreach (var part in parts)
        {
            if (!firstPart) builder.AppendLine(",");
            firstPart = false;

            var pivots = part.SkinningPivots ?? Array.Empty<Vector3>();
            builder.Append("  { name = ").Append(QuoteLua(part.Name)).AppendLine(",");
            builder.AppendLine("    pivots = {");
            for (var anchor = 0; anchor < 6; anchor++)
            {
                var pivot = anchor < pivots.Count ? pivots[anchor] : Vector3.Zero;
                builder.Append("      {").Append(LuaNumber(pivot.X)).Append(", ")
                    .Append(LuaNumber(pivot.Y)).Append(", ").Append(LuaNumber(pivot.Z)).AppendLine("},");
            }
            builder.AppendLine("    },");
            builder.AppendLine("    bindRotations = {");
            var bindRotations = part.SkinningBindRotations ?? Array.Empty<Vector3>();
            for (var anchor = 0; anchor < 6; anchor++)
            {
                var rotation = anchor < bindRotations.Count ? bindRotations[anchor] : Vector3.Zero;
                builder.Append("      {").Append(LuaNumber(rotation.X)).Append(", ")
                    .Append(LuaNumber(rotation.Y)).Append(", ").Append(LuaNumber(rotation.Z)).AppendLine("},");
            }
            builder.AppendLine("    },");
            builder.AppendLine("    channels = {");

            var byTexture = new Dictionary<int, List<IReadOnlyList<SkinningWeight>>>();
            foreach (var face in part.Faces)
            {
                if (face.TextureIndex < 0 || face.TextureIndex >= textures.Count)
                    continue;

                if (!byTexture.TryGetValue(face.TextureIndex, out var vertexWeights))
                {
                    vertexWeights = [];
                    byTexture.Add(face.TextureIndex, vertexWeights);
                }

                for (var corner = 0; corner < face.VertexIndices.Count; corner++)
                {
                    var weights = face.SkinningWeights is not null && corner < face.SkinningWeights.Length
                        ? face.SkinningWeights[corner]
                        : null;
                    vertexWeights.Add(weights ?? [new SkinningWeight(0, 1f)]);
                }
            }

            var firstChannel = true;
            foreach (var pair in byTexture.OrderBy(pair => pair.Key))
            {
                if (!firstChannel) builder.AppendLine(",");
                firstChannel = false;

                // Figura prefixes texture-set names with their containing avatar folder.
                // This model lives under models/, so getAllVertices() uses "models.<name>".
                var textureName = "models." + textures[pair.Key].Name;
                builder.Append("      { texture = ").Append(QuoteLua(textureName)).AppendLine(", weights = {");
                foreach (var vertexWeights in pair.Value)
                {
                    var flattened = new float[6];
                    foreach (var weight in vertexWeights)
                    {
                        if (weight.AnchorIndex >= 0 && weight.AnchorIndex < flattened.Length &&
                            float.IsFinite(weight.Weight) && weight.Weight > 0f)
                            flattened[weight.AnchorIndex] += weight.Weight;
                    }

                    var sum = flattened.Sum();
                    if (sum <= 1e-6f)
                    {
                        flattened[0] = 1f;
                        sum = 1f;
                    }

                    builder.Append("        {");
                    var firstWeight = true;
                    for (var anchor = 0; anchor < flattened.Length; anchor++)
                    {
                        if (flattened[anchor] <= 1e-6f)
                            continue;
                        if (!firstWeight) builder.Append(", ");
                        firstWeight = false;
                        builder.Append("{").Append(anchor + 1).Append(", ")
                            .Append(LuaNumber(flattened[anchor] / sum)).Append("}");
                    }
                    builder.AppendLine("},");
                }
                builder.Append("      }}");
            }

            builder.AppendLine();
            builder.Append("    }}");
        }

        builder.AppendLine();
        builder.AppendLine("}");
        builder.AppendLine("local initialized = false");
        builder.AppendLine("local function initializeSkinning()");
        builder.Append("  local root = models[").Append(QuoteLua(ModelRootName)).AppendLine("]");
        builder.Append("  local rig = root and root[").Append(QuoteLua(RigGroupName)).AppendLine("]");
        builder.AppendLine("  if not rig then return false end");
        builder.AppendLine("  for _, mesh in ipairs(meshSpecs) do");
        builder.AppendLine("    mesh.part = rig[mesh.name]");
        builder.AppendLine("    if not mesh.part then return false end");
        builder.AppendLine("    local allVertices = mesh.part:getAllVertices()");
        builder.AppendLine("    mesh.bindInverse = {}");
        builder.AppendLine("    for anchor = 1, 6 do");
        builder.AppendLine("      mesh.bindInverse[anchor] = matrices.rotation4(mesh.bindRotations[anchor]):inverted()");
        builder.AppendLine("    end");
        builder.AppendLine("    for _, channel in ipairs(mesh.channels) do");
        builder.AppendLine("      channel.vertices = allVertices[channel.texture]");
        builder.AppendLine("      if not channel.vertices then return false end");
        builder.AppendLine("      channel.base = {}");
        builder.AppendLine("      for index, vertex in ipairs(channel.vertices) do");
        builder.AppendLine("        local pos = vertex:getPos()");
        builder.AppendLine("        local normal = vertex:getNormal()");
        builder.AppendLine("        channel.base[index] = {pos.x, pos.y, pos.z, normal.x, normal.y, normal.z}");
        builder.AppendLine("      end");
        builder.AppendLine("    end");
        builder.AppendLine("  end");
        builder.AppendLine("  initialized = true");
        builder.AppendLine("  return true");
        builder.AppendLine("end");

        builder.AppendLine("local function updateSkinning()");
        builder.AppendLine("  if not initialized and not initializeSkinning() then return end");
        builder.AppendLine("  local state = {}");
        builder.AppendLine("  for index, part in ipairs(anchorParts) do");
        builder.AppendLine("    state[index] = {rotation = matrices.rotation4(part:getOriginRot()), position = part:getOriginPos()}");
        builder.AppendLine("  end");
        builder.AppendLine("  for _, mesh in ipairs(meshSpecs) do");
        builder.AppendLine("    mesh.deltaRotations = {}");
        builder.AppendLine("    for anchor = 1, 6 do");
        builder.AppendLine("      mesh.deltaRotations[anchor] = state[anchor].rotation:copy():rightMultiply(mesh.bindInverse[anchor])");
        builder.AppendLine("    end");
        builder.AppendLine("    for _, channel in ipairs(mesh.channels) do");
        builder.AppendLine("      local vertices = channel.vertices");
        builder.AppendLine("      for index, vertex in ipairs(vertices) do");
        builder.AppendLine("        local base = channel.base[index]");
        builder.AppendLine("        local weights = channel.weights[index]");
        builder.AppendLine("        if base and weights then");
        builder.AppendLine("          local px, py, pz = 0, 0, 0");
        builder.AppendLine("          local nx, ny, nz = 0, 0, 0");
        builder.AppendLine("          for _, influence in ipairs(weights) do");
        builder.AppendLine("            local anchor, weight = influence[1], influence[2]");
        builder.AppendLine("            local pivot = mesh.pivots[anchor]");
        builder.AppendLine("            local transform = state[anchor]");
        builder.AppendLine("            local deltaRotation = mesh.deltaRotations[anchor]");
            builder.AppendLine("            local relative = deltaRotation:apply(base[1] - pivot[1], base[2] - pivot[2], base[3] - pivot[3])");
        builder.AppendLine("            px = px + (pivot[1] + transform.position.x + relative.x) * weight");
        builder.AppendLine("            py = py + (pivot[2] + transform.position.y + relative.y) * weight");
        builder.AppendLine("            pz = pz + (pivot[3] + transform.position.z + relative.z) * weight");
        builder.AppendLine("            local normal = deltaRotation:applyDir(base[4], base[5], base[6])");
        builder.AppendLine("            nx = nx + normal.x * weight");
        builder.AppendLine("            ny = ny + normal.y * weight");
        builder.AppendLine("            nz = nz + normal.z * weight");
        builder.AppendLine("          end");
        builder.AppendLine("          local normalLength = math.sqrt(nx * nx + ny * ny + nz * nz)");
        builder.AppendLine("          if normalLength > 0 then nx, ny, nz = nx / normalLength, ny / normalLength, nz / normalLength end");
        builder.AppendLine("          vertex:setPos(px, py, pz)");
        builder.AppendLine("          vertex:setNormal(nx, ny, nz)");
        builder.AppendLine("        end");
        builder.AppendLine("      end");
        builder.AppendLine("    end");
        builder.AppendLine("  end");
        builder.AppendLine("end");
        builder.AppendLine("events.RENDER:register(updateSkinning)");

        return Encoding.UTF8.GetBytes(builder.ToString());
    }

    private static string QuoteLua(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string LuaNumber(float value) =>
        value.ToString("R", CultureInfo.InvariantCulture);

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
                $"Unsupported Figura parent type '{part.ParentType}'. Use Head, Body, RightArm, LeftArm, RightLeg, or LeftLeg.");

        if (part.Vertices.Count == 0 || part.Faces.Count == 0)
            throw new InvalidDataException($"Mesh part '{part.Name}' contains no geometry.");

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
        "RightArm" => [5f, 22f, 0f],
        "LeftArm" => [-5f, 22f, 0f],
        "RightLeg" => [1.9f, 12f, 0f],
        "LeftLeg" => [-1.9f, 12f, 0f],
        _ => [0f, 0f, 0f]
    };

    private static int ParentTypeOrder(string parentType) => parentType switch
    {
        RigGroupName => 0,
        "Head" => 1,
        "Body" => 2,
        "RightArm" => 3,
        "LeftArm" => 4,
        "RightLeg" => 5,
        "LeftLeg" => 6,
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
