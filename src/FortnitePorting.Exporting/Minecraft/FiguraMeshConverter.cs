using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CUE4Parse_Conversion.Dto;
using FortnitePorting.CUE4Parse.Models.Fortnite.Enums;

namespace FortnitePorting.Exporting.Minecraft;

/// <summary>
/// Converts the highest-detail non-Nanite LOD (LOD0 in the normal Unreal LOD
/// ordering) into a static Figura mesh. Every supplied vertex and triangle is
/// retained; no mesh decimation or vertex welding is performed.
/// </summary>
public static class FiguraMeshConverter
{
    /// <summary>
    /// Converts the DTO's triangle sections into Blockbench mesh data.
    ///
    /// The UV remapper receives a material slot and a normalized Unreal UV.
    /// It must return pixel coordinates in that material's own texture.
    /// </summary>
    public static FiguraAvatarWriter.MeshPart Convert(
        SkeletalMeshDto source,
        string name,
        EFortCustomPartType partType,
        Func<int, int>? textureIndexResolver = null,
        Func<int, int>? uvSetResolver = null,
        Func<int, Vector2, Vector2>? remapUv = null,
        float unrealCentimetersToBlockbenchPixels = 32f / 180f,
        bool flipV = false,
        bool reverseWinding = true,
        bool rotate180Degrees = true)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (!float.IsFinite(unrealCentimetersToBlockbenchPixels) ||
            unrealCentimetersToBlockbenchPixels <= 0f)
            throw new ArgumentOutOfRangeException(nameof(unrealCentimetersToBlockbenchPixels));

        var lod = source.LODs.FirstOrDefault(candidate => !candidate.IsNanite)
            ?? source.LODs.FirstOrDefault()
            ?? throw new InvalidOperationException($"Skeletal mesh '{source.Name}' contains no usable LOD.");

        if (lod.Vertices.Length == 0 || lod.Indices.Length == 0)
            throw new InvalidOperationException($"Skeletal mesh '{source.Name}' has no vertex or index data.");

        var vertices = new List<Vector3>(lod.Vertices.Length);
        foreach (var vertex in lod.Vertices)
        {
            // Convert the Fortnite local axes into Blockbench coordinates, with Y up.
            var position = new Vector3(
                (float)vertex.Position.X,
                (float)vertex.Position.Z,
                (float)vertex.Position.Y);

            // Turn the full avatar around its vertical axis without changing its
            // UVs, winding, scale, or relative bone/vertex positions.
            if (rotate180Degrees)
            {
                position.X = -position.X;
                position.Z = -position.Z;
            }

            // 180 Unreal centimeters map to the standard 32-unit player model height.
            position *= unrealCentimetersToBlockbenchPixels;

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                throw new InvalidOperationException($"Skeletal mesh '{source.Name}' contains a non-finite vertex.");

            vertices.Add(position);
        }

        var faces = new List<FiguraAvatarWriter.MeshFace>();
        foreach (var section in lod.Sections)
        {
            if (section.NumFaces <= 0)
                continue;

            if (section.FirstIndex < 0 ||
                section.NumFaces > (lod.Indices.Length - section.FirstIndex) / 3)
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' contains an invalid section index range.");

            var textureIndex = textureIndexResolver?.Invoke(section.MaterialIndex) ?? 0;
            if (textureIndex < 0)
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' resolved material slot {section.MaterialIndex} to an invalid texture index.");

            var uvSet = uvSetResolver?.Invoke(section.MaterialIndex) ?? 0;
            if (uvSet < 0 || uvSet > lod.ExtraUvs.Length)
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' resolved material slot {section.MaterialIndex} to missing UV set {uvSet}.");

            for (var faceIndex = 0; faceIndex < section.NumFaces; faceIndex++)
            {
                var indexOffset = section.FirstIndex + faceIndex * 3;
                var a = CheckedIndex(lod.Indices[indexOffset], lod.Vertices.Length, source.Name);
                var b = CheckedIndex(lod.Indices[indexOffset + 1], lod.Vertices.Length, source.Name);
                var c = CheckedIndex(lod.Indices[indexOffset + 2], lod.Vertices.Length, source.Name);

                var uvA = ConvertUv(a, uvSet, section.MaterialIndex);
                var uvB = ConvertUv(b, uvSet, section.MaterialIndex);
                var uvC = ConvertUv(c, uvSet, section.MaterialIndex);

                var indices = reverseWinding ? new[] { a, c, b } : new[] { a, b, c };
                var uvs = reverseWinding ? new[] { uvA, uvC, uvB } : new[] { uvA, uvB, uvC };
                faces.Add(new FiguraAvatarWriter.MeshFace(indices, uvs, textureIndex));
            }
        }

        if (faces.Count == 0)
            throw new InvalidOperationException($"Skeletal mesh '{source.Name}' has no triangles in its selected LOD.");

        return new FiguraAvatarWriter.MeshPart(
            Name: name,
            ParentType: MapParentType(partType),
            Vertices: vertices,
            Faces: faces);

        Vector2 ConvertUv(int vertexIndex, int selectedUvSet, int materialIndex)
        {
            var sourceUv = selectedUvSet == 0
                ? lod.Vertices[vertexIndex].Uv
                : lod.ExtraUvs[selectedUvSet - 1][vertexIndex];

            if (!float.IsFinite(sourceUv.U) || !float.IsFinite(sourceUv.V))
                throw new InvalidOperationException($"Skeletal mesh '{source.Name}' contains a non-finite UV coordinate.");

            var normalized = new Vector2(sourceUv.U, flipV ? 1f - sourceUv.V : sourceUv.V);
            var pixel = remapUv is null
                ? normalized
                : remapUv(materialIndex, normalized);

            if (!float.IsFinite(pixel.X) || !float.IsFinite(pixel.Y))
                throw new InvalidOperationException($"The UV remapper returned a non-finite coordinate for '{source.Name}'.");

            return pixel;
        }
    }

    private static int CheckedIndex(uint value, int vertexCount, string meshName)
    {
        if (value >= vertexCount)
            throw new InvalidOperationException(
                $"Skeletal mesh '{meshName}' contains triangle index {value} outside its {vertexCount} vertices.");

        return checked((int)value);
    }

    private static string MapParentType(EFortCustomPartType partType) => partType switch
    {
        EFortCustomPartType.Head => "Head",
        EFortCustomPartType.Face => "Head",
        EFortCustomPartType.Hat => "Head",
        EFortCustomPartType.Body => "Body",
        EFortCustomPartType.Backpack => "Body",
        EFortCustomPartType.MiscOrTail => "Body",
        EFortCustomPartType.Gameplay => "Body",
        _ => throw new ArgumentOutOfRangeException(nameof(partType), partType, "Unsupported Fortnite character part type.")
    };
}
