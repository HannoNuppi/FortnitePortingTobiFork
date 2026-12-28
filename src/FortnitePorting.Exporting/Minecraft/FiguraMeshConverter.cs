using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse_Conversion.Dto;
using FortnitePorting.CUE4Parse.Models.Fortnite.Enums;

namespace FortnitePorting.Exporting.Minecraft;

/// <summary>
/// Converts the highest-detail non-Nanite LOD into native Figura meshes.
/// Geometry is retained at full resolution, then triangles are assigned to
/// Figura's six standard player joints using the source skin weights.
/// </summary>
public static class FiguraMeshConverter
{
    private const int BodyAnchor = 0;
    private const int HeadAnchor = 1;
    private const int RightArmAnchor = 2;
    private const int LeftArmAnchor = 3;
    private const int RightLegAnchor = 4;
    private const int LeftLegAnchor = 5;
    private const int AnchorCount = 6;

    private sealed class AnchorMeshBuilder(string parentType)
    {
        public string ParentType { get; } = parentType;
        public List<Vector3> Vertices { get; } = [];
        public List<FiguraAvatarWriter.MeshFace> Faces { get; } = [];
        public Dictionary<int, int> SourceToLocalVertex { get; } = [];
    }

    private readonly record struct AnchorWeight(int AnchorIndex, float Weight);

    /// <summary>
    /// Converts the DTO into up to six meshes, one for each Minecraft player joint.
    /// The reference pose is baked into the Minecraft neutral pose. Figura then
    /// applies its native Head/Body/Arm/Leg transforms during normal rendering.
    /// </summary>
    public static IReadOnlyList<FiguraAvatarWriter.MeshPart> Convert(
        SkeletalMeshDto source,
        string name,
        EFortCustomPartType partType,
        Func<int, int>? textureIndexResolver = null,
        Func<int, int>? uvSetResolver = null,
        Func<int, Vector2, Vector2>? remapUv = null,
        float unrealCentimetersToBlockbenchPixels = 32f / 180f,
        bool flipV = false,
        bool reverseWinding = false,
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
        var sourcePivots = BuildAnchorSourcePivots(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms,
            unrealCentimetersToBlockbenchPixels,
            rotate180Degrees);
        var inverseBindRotations = BuildAnchorInverseBindRotations(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms,
            rotate180Degrees);
        var targetPivots = BuildAnchorTargetPivots();

        var vertices = new Vector3[lod.Vertices.Length];
        var vertexWeights = new IReadOnlyList<AnchorWeight>[lod.Vertices.Length];

        for (var vertexIndex = 0; vertexIndex < lod.Vertices.Length; vertexIndex++)
        {
            var vertex = lod.Vertices[vertexIndex];
            var sourcePosition = ConvertPosition(
                vertex.Position,
                unrealCentimetersToBlockbenchPixels,
                rotate180Degrees);

            if (!float.IsFinite(sourcePosition.X) ||
                !float.IsFinite(sourcePosition.Y) ||
                !float.IsFinite(sourcePosition.Z))
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' contains a non-finite vertex.");

            var weights = BuildVertexWeights(vertex.Influences, boneAnchorIndices);
            vertexWeights[vertexIndex] = weights;
            vertices[vertexIndex] = RetargetReferencePose(
                sourcePosition,
                weights,
                sourcePivots,
                inverseBindRotations,
                targetPivots);
        }

        var builders = new AnchorMeshBuilder[AnchorCount];
        for (var anchor = 0; anchor < AnchorCount; anchor++)
            builders[anchor] = new AnchorMeshBuilder(ParentTypeForAnchor(anchor));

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

                var anchor = DominantFaceAnchor(
                    vertexWeights[a],
                    vertexWeights[b],
                    vertexWeights[c]);
                var builder = builders[anchor];

                var localA = GetOrAddVertex(builder, a, vertices);
                var localB = GetOrAddVertex(builder, b, vertices);
                var localC = GetOrAddVertex(builder, c, vertices);

                var uvA = ConvertUv(a, uvSet, section.MaterialIndex);
                var uvB = ConvertUv(b, uvSet, section.MaterialIndex);
                var uvC = ConvertUv(c, uvSet, section.MaterialIndex);

                var indices = reverseWinding
                    ? new[] { localA, localC, localB }
                    : new[] { localA, localB, localC };
                var uvs = reverseWinding
                    ? new[] { uvA, uvC, uvB }
                    : new[] { uvA, uvB, uvC };

                builder.Faces.Add(new FiguraAvatarWriter.MeshFace(
                    indices,
                    uvs,
                    textureIndex));
            }
        }

        var result = builders
            .Where(builder => builder.Faces.Count > 0)
            .Select(builder => new FiguraAvatarWriter.MeshPart(
                Name: $"{name}_{builder.ParentType}",
                ParentType: builder.ParentType,
                Vertices: builder.Vertices,
                Faces: builder.Faces))
            .ToArray();

        if (result.Length == 0)
            throw new InvalidOperationException(
                $"Skeletal mesh '{source.Name}' has no triangles in its selected LOD.");

        return result;

        Vector2 ConvertUv(int vertexIndex, int selectedUvSet, int materialIndex)
        {
            var sourceUv = selectedUvSet == 0
                ? lod.Vertices[vertexIndex].Uv
                : lod.ExtraUvs[selectedUvSet - 1][vertexIndex];

            if (!float.IsFinite(sourceUv.U) || !float.IsFinite(sourceUv.V))
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' contains a non-finite UV coordinate.");

            var normalized = new Vector2(
                sourceUv.U,
                flipV ? 1f - sourceUv.V : sourceUv.V);
            var pixel = remapUv is null
                ? normalized
                : remapUv(materialIndex, normalized);

            if (!float.IsFinite(pixel.X) || !float.IsFinite(pixel.Y))
                throw new InvalidOperationException(
                    $"The UV remapper returned a non-finite coordinate for '{source.Name}'.");

            return pixel;
        }
    }

    private static int GetOrAddVertex(
        AnchorMeshBuilder builder,
        int sourceIndex,
        IReadOnlyList<Vector3> sourceVertices)
    {
        if (builder.SourceToLocalVertex.TryGetValue(sourceIndex, out var existing))
            return existing;

        var localIndex = builder.Vertices.Count;
        builder.Vertices.Add(sourceVertices[sourceIndex]);
        builder.SourceToLocalVertex.Add(sourceIndex, localIndex);
        return localIndex;
    }

    private static int DominantFaceAnchor(
        IReadOnlyList<AnchorWeight> a,
        IReadOnlyList<AnchorWeight> b,
        IReadOnlyList<AnchorWeight> c)
    {
        Span<float> totals = stackalloc float[AnchorCount];
        totals.Clear();
        AddWeights(a, totals);
        AddWeights(b, totals);
        AddWeights(c, totals);

        var selected = BodyAnchor;
        var maximum = totals[selected];
        for (var anchor = 1; anchor < AnchorCount; anchor++)
        {
            if (totals[anchor] > maximum)
            {
                maximum = totals[anchor];
                selected = anchor;
            }
        }

        return selected;

        static void AddWeights(IReadOnlyList<AnchorWeight> weights, Span<float> totals)
        {
            foreach (var weight in weights)
            {
                if (weight.AnchorIndex >= 0 &&
                    weight.AnchorIndex < AnchorCount &&
                    float.IsFinite(weight.Weight) &&
                    weight.Weight > 0f)
                    totals[weight.AnchorIndex] += weight.Weight;
            }
        }
    }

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
        var tokens = value.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var left = value.Contains("left", StringComparison.Ordinal) ||
                   tokens.Any(token => token is "l" or "lf");
        var right = value.Contains("right", StringComparison.Ordinal) ||
                    tokens.Any(token => token is "r" or "rt");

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
            RightArmAnchor or LeftArmAnchor => value.Contains("upperarm", StringComparison.Ordinal) ? 0 :
                value.Contains("clavicle", StringComparison.Ordinal) || value.Contains("shoulder", StringComparison.Ordinal) ? 1 : 10,
            RightLegAnchor or LeftLegAnchor => value.Contains("thigh", StringComparison.Ordinal) || value.Contains("upperleg", StringComparison.Ordinal) ? 0 : 10,
            _ => 10
        };
    }

    private static Vector3[] BuildAnchorSourcePivots(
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

    private static Quaternion[] BuildAnchorInverseBindRotations(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms,
        bool rotate180Degrees)
    {
        var rotations = new Quaternion[AnchorCount];
        Array.Fill(rotations, Quaternion.Identity);
        if (bones.Count == 0)
            return rotations;

        for (var anchor = 0; anchor < AnchorCount; anchor++)
        {
            var selected = FindAnchorBone(bones, boneAnchorIndices, anchor);
            var source = componentTransforms[selected].Rotation;

            // Rotate the quaternion through the same basis as ConvertPosition.
            // The base axis permutation is (Z, X, Y); the optional 180-degree
            // yaw negates the converted X and Z components.
            var converted = new Quaternion(
                rotate180Degrees ? -source.Z : source.Z,
                source.X,
                rotate180Degrees ? -source.Y : source.Y,
                source.W);
            var lengthSquared = converted.LengthSquared();
            if (!float.IsFinite(lengthSquared) || lengthSquared <= 1e-12f)
                continue;

            rotations[anchor] = Quaternion.Inverse(Quaternion.Normalize(converted));
        }

        return rotations;
    }

    private static Vector3[] BuildAnchorTargetPivots()
    {
        return
        [
            ParentTypeOrigin("Body"),
            ParentTypeOrigin("Head"),
            ParentTypeOrigin("RightArm"),
            ParentTypeOrigin("LeftArm"),
            ParentTypeOrigin("RightLeg"),
            ParentTypeOrigin("LeftLeg")
        ];
    }

    private static Vector3 RetargetReferencePose(
        Vector3 position,
        IReadOnlyList<AnchorWeight> weights,
        IReadOnlyList<Vector3> sourcePivots,
        IReadOnlyList<Quaternion> inverseBindRotations,
        IReadOnlyList<Vector3> targetPivots)
    {
        var result = Vector3.Zero;
        var total = 0f;

        foreach (var weight in weights)
        {
            if (weight.AnchorIndex < 0 ||
                weight.AnchorIndex >= AnchorCount ||
                !float.IsFinite(weight.Weight) ||
                weight.Weight <= 0f)
                continue;

            var anchor = weight.AnchorIndex;
            var relative = position - sourcePivots[anchor];
            var corrected = Vector3.Transform(relative, inverseBindRotations[anchor]);
            result += (targetPivots[anchor] + corrected) * weight.Weight;
            total += weight.Weight;
        }

        if (total <= 1e-6f)
            return targetPivots[BodyAnchor] +
                   Vector3.Transform(position - sourcePivots[BodyAnchor], inverseBindRotations[BodyAnchor]);

        return result / total;
    }

    private static IReadOnlyList<AnchorWeight> BuildVertexWeights(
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
            return [new AnchorWeight(BodyAnchor, 1f)];

        var result = new List<AnchorWeight>(AnchorCount);
        for (var anchor = 0; anchor < weights.Length; anchor++)
        {
            if (weights[anchor] <= 1e-6f)
                continue;

            result.Add(new AnchorWeight(anchor, weights[anchor] / total));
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

    private static string ParentTypeForAnchor(int anchor) => anchor switch
    {
        BodyAnchor => "Body",
        HeadAnchor => "Head",
        RightArmAnchor => "RightArm",
        LeftArmAnchor => "LeftArm",
        RightLegAnchor => "RightLeg",
        LeftLegAnchor => "LeftLeg",
        _ => throw new ArgumentOutOfRangeException(nameof(anchor))
    };

    private static Vector3 ParentTypeOrigin(string parentType) => parentType switch
    {
        "Head" or "Body" => new Vector3(0f, 24f, 0f),
        "RightArm" => new Vector3(5f, 22f, 0f),
        "LeftArm" => new Vector3(-5f, 22f, 0f),
        "RightLeg" => new Vector3(1.9f, 12f, 0f),
        "LeftLeg" => new Vector3(-1.9f, 12f, 0f),
        _ => Vector3.Zero
    };

    private static Vector3 ConvertPosition(FVector position, float scale, bool rotate180Degrees)
    {
        // The uploaded in-game avatar bounds show that Fortnite's mesh-local X axis
        // is the character's vertical axis for this asset family. Map it to Blockbench Y,
        // move the former vertical axis to the horizontal plane, then apply the requested
        // 180-degree turn around the new vertical axis.
        var converted = new Vector3(position.Z, position.X, position.Y);
        if (rotate180Degrees)
        {
            converted.X = -converted.X;
            converted.Z = -converted.Z;
        }

        return converted * scale;
    }
}
