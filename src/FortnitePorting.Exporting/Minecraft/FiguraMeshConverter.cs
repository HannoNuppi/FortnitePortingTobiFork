using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CUE4Parse.UE4.Objects.Core.Math;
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

        var boneAnchorIndices = BuildBoneAnchorMap(source.Bones);
        var boneComponentTransforms = BuildBoneComponentTransforms(source.Bones);
        var skinningPivots = BuildSkinningPivots(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms,
            unrealCentimetersToBlockbenchPixels,
            rotate180Degrees);
        var skinningBindRotations = BuildSkinningBindRotations(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms);

        var vertexSkinning = new IReadOnlyList<FiguraAvatarWriter.SkinningWeight>[lod.Vertices.Length];
        var vertices = new List<Vector3>(lod.Vertices.Length);
        for (var vertexIndex = 0; vertexIndex < lod.Vertices.Length; vertexIndex++)
        {
            var vertex = lod.Vertices[vertexIndex];
            // Convert the Fortnite local axes into Blockbench coordinates, with Y up.
            var position = ConvertPosition(vertex.Position, unrealCentimetersToBlockbenchPixels, rotate180Degrees);

            if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                throw new InvalidOperationException($"Skeletal mesh '{source.Name}' contains a non-finite vertex.");

            vertices.Add(position);
            vertexSkinning[vertexIndex] = BuildVertexSkinning(vertex.Influences, boneAnchorIndices);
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
                var skinning = reverseWinding
                    ? new[] { vertexSkinning[a], vertexSkinning[c], vertexSkinning[b] }
                    : new[] { vertexSkinning[a], vertexSkinning[b], vertexSkinning[c] };
                faces.Add(new FiguraAvatarWriter.MeshFace(indices, uvs, textureIndex, skinning));
            }
        }

        if (faces.Count == 0)
            throw new InvalidOperationException($"Skeletal mesh '{source.Name}' has no triangles in its selected LOD.");

        return new FiguraAvatarWriter.MeshPart(
            Name: name,
            ParentType: "FortniteRig",
            Vertices: vertices,
            Faces: faces,
            SkinningPivots: skinningPivots,
            SkinningBindRotations: skinningBindRotations);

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

    private const int BodyAnchor = 0;
    private const int HeadAnchor = 1;
    private const int RightArmAnchor = 2;
    private const int LeftArmAnchor = 3;
    private const int RightLegAnchor = 4;
    private const int LeftLegAnchor = 5;
    private const int AnchorCount = 6;

    private static FTransform[] BuildBoneComponentTransforms(IReadOnlyList<MeshBoneDto> bones)
    {
        var transforms = new FTransform[bones.Count];
        for (var i = 0; i < bones.Count; i++)
        {
            var bone = bones[i];
            var parent = bone.ParentIndex;
            transforms[i] = parent >= 0 && parent < i
                ? bone.Transform * transforms[parent]
                : bone.Transform;
        }

        return transforms;
    }

    private static int[] BuildBoneAnchorMap(IReadOnlyList<MeshBoneDto> bones)
    {
        var result = new int[bones.Count];
        for (var i = 0; i < bones.Count; i++)
        {
            var current = i;
            var anchor = BodyAnchor;
            while (current >= 0 && current < bones.Count)
            {
                var matched = ClassifyBoneName(bones[current].Name);
                if (matched >= 0)
                {
                    anchor = matched;
                    break;
                }

                current = bones[current].ParentIndex;
            }

            result[i] = anchor;
        }

        return result;
    }

    private static int ClassifyBoneName(string name)
    {
        var value = name.ToLowerInvariant();
        var left = value.Contains("left", StringComparison.Ordinal) ||
                   value.Contains("_l", StringComparison.Ordinal) ||
                   value.StartsWith("l_", StringComparison.Ordinal) ||
                   value.EndsWith("_l", StringComparison.Ordinal);
        var right = value.Contains("right", StringComparison.Ordinal) ||
                    value.Contains("_r", StringComparison.Ordinal) ||
                    value.StartsWith("r_", StringComparison.Ordinal) ||
                    value.EndsWith("_r", StringComparison.Ordinal);

        if (value.Contains("head", StringComparison.Ordinal) ||
            value.Contains("neck", StringComparison.Ordinal) ||
            value.Contains("face", StringComparison.Ordinal) ||
            value.Contains("facial", StringComparison.Ordinal) ||
            value.Contains("jaw", StringComparison.Ordinal) ||
            value.Contains("eye", StringComparison.Ordinal))
            return HeadAnchor;

        if (value.Contains("arm", StringComparison.Ordinal) ||
            value.Contains("hand", StringComparison.Ordinal) ||
            value.Contains("clavicle", StringComparison.Ordinal) ||
            value.Contains("shoulder", StringComparison.Ordinal) ||
            value.Contains("elbow", StringComparison.Ordinal) ||
            value.Contains("wrist", StringComparison.Ordinal))
        {
            if (left) return LeftArmAnchor;
            if (right) return RightArmAnchor;
        }

        if (value.Contains("thigh", StringComparison.Ordinal) ||
            value.Contains("leg", StringComparison.Ordinal) ||
            value.Contains("calf", StringComparison.Ordinal) ||
            value.Contains("foot", StringComparison.Ordinal) ||
            value.Contains("knee", StringComparison.Ordinal) ||
            value.Contains("ankle", StringComparison.Ordinal) ||
            value.Contains("toe", StringComparison.Ordinal))
        {
            if (left) return LeftLegAnchor;
            if (right) return RightLegAnchor;
        }

        return -1;
    }

    private static Vector3[] BuildSkinningPivots(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms,
        float scale,
        bool rotate180Degrees)
    {
        var pivots = new Vector3[AnchorCount];
        if (bones.Count == 0)
            return pivots;

        for (var anchor = 0; anchor < AnchorCount; anchor++)
        {
            var selected = FindAnchorBone(bones, boneAnchorIndices, anchor);
            pivots[anchor] = ConvertPosition(
                componentTransforms[selected].Translation,
                scale,
                rotate180Degrees);
        }

        return pivots;
    }

    private static Vector3[] BuildSkinningBindRotations(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms)
    {
        var rotations = new Vector3[AnchorCount];
        if (bones.Count == 0)
            return rotations;

        for (var anchor = 0; anchor < AnchorCount; anchor++)
        {
            var selected = FindAnchorBone(bones, boneAnchorIndices, anchor);
            var rotation = componentTransforms[selected].Rotation;

            // Convert the quaternion's axial vector through the same reflected
            // coordinate basis used for Fortnite positions, including the 180 turn.
            var x = rotation.X;
            var y = -rotation.Z;
            var z = rotation.Y;
            var w = rotation.W;
            var length = MathF.Sqrt(x * x + y * y + z * z + w * w);
            if (!float.IsFinite(length) || length <= 1e-6f)
            {
                rotations[anchor] = Vector3.Zero;
                continue;
            }

            x /= length;
            y /= length;
            z /= length;
            w /= length;

            // Figura's rotation4 uses Z * Y * X Euler composition.
            var sinPitch = Math.Clamp(2f * (w * y - z * x), -1f, 1f);
            var pitch = MathF.Asin(sinPitch);
            var cosPitch = MathF.Cos(pitch);
            float roll;
            float yaw;
            if (MathF.Abs(cosPitch) > 1e-5f)
            {
                roll = MathF.Atan2(2f * (w * x + y * z), 1f - 2f * (x * x + y * y));
                yaw = MathF.Atan2(2f * (w * z + x * y), 1f - 2f * (y * y + z * z));
            }
            else
            {
                roll = MathF.Atan2(-2f * (y * z - w * x), 1f - 2f * (x * x + z * z));
                yaw = 0f;
            }

            const float radiansToDegrees = 180f / MathF.PI;
            rotations[anchor] = new Vector3(
                roll * radiansToDegrees,
                pitch * radiansToDegrees,
                yaw * radiansToDegrees);
        }

        return rotations;
    }

    private static int FindAnchorBone(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        int anchor)
    {
        var candidates = Enumerable.Range(0, bones.Count)
            .Where(index => boneAnchorIndices[index] == anchor)
            .ToArray();
        if (candidates.Length == 0)
            return 0;

        return candidates
            .OrderBy(index => AnchorBonePriority(bones[index].Name, anchor))
            .ThenBy(index => index)
            .First();
    }

    private static int AnchorBonePriority(string name, int anchor)
    {
        var value = name.ToLowerInvariant();
        return anchor switch
        {
            BodyAnchor => value.Contains("pelvis", StringComparison.Ordinal) || value.Contains("hip", StringComparison.Ordinal) ? 0 :
                value.Contains("root", StringComparison.Ordinal) ? 1 : value.Contains("spine", StringComparison.Ordinal) ? 2 : 10,
            HeadAnchor => value.Contains("head", StringComparison.Ordinal) ? 0 : value.Contains("neck", StringComparison.Ordinal) ? 1 : 10,
            RightArmAnchor or LeftArmAnchor => value.Contains("upperarm", StringComparison.Ordinal) || value.Contains("clavicle", StringComparison.Ordinal) || value.Contains("shoulder", StringComparison.Ordinal) ? 0 : 10,
            RightLegAnchor or LeftLegAnchor => value.Contains("thigh", StringComparison.Ordinal) || value.Contains("upperleg", StringComparison.Ordinal) ? 0 : 10,
            _ => 10
        };
    }

    private static Vector3 ConvertPosition(FVector position, float scale, bool rotate180Degrees)
    {
        var converted = new Vector3(position.X, position.Z, position.Y);
        if (rotate180Degrees)
        {
            converted.X = -converted.X;
            converted.Z = -converted.Z;
        }

        return converted * scale;
    }

    private static IReadOnlyList<FiguraAvatarWriter.SkinningWeight> BuildVertexSkinning(
        IReadOnlyList<MeshBoneInfluenceDto> influences,
        IReadOnlyList<int> boneAnchorIndices)
    {
        var weights = new float[AnchorCount];
        foreach (var influence in influences)
        {
            if (influence.Bone >= boneAnchorIndices.Count ||
                !float.IsFinite(influence.Weight) ||
                influence.Weight <= 0f)
                continue;

            weights[boneAnchorIndices[influence.Bone]] += influence.Weight;
        }

        var total = weights.Sum();
        if (!float.IsFinite(total) || total <= 1e-6f)
            return [new FiguraAvatarWriter.SkinningWeight(BodyAnchor, 1f)];

        var result = new List<FiguraAvatarWriter.SkinningWeight>(AnchorCount);
        for (var i = 0; i < weights.Length; i++)
        {
            if (weights[i] <= 1e-6f)
                continue;

            result.Add(new FiguraAvatarWriter.SkinningWeight(i, weights[i] / total));
        }

        return result;
    }
    private static int CheckedIndex(uint value, int vertexCount, string meshName)
    {
        if (value >= vertexCount)
            throw new InvalidOperationException(
                $"Skeletal mesh '{meshName}' contains triangle index {value} outside its {vertexCount} vertices.");

        return checked((int)value);
    }

    private static string MapParentType(EFortCustomPartType partType) => "FortniteRig";
}
