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
        "LeftLeg"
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
                $"Unsupported Figura parent type '{part.ParentType}'. Use Head, Body, RightArm, LeftArm, RightLeg, or LeftLeg.");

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

            if (part.ParentType != "Body")
                throw new InvalidDataException(
                    $"Runtime-skinned mesh '{part.Name}' must be parented to Body.");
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
