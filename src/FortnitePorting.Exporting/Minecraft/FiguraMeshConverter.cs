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
    private const float TargetCrossSectionScale = 1.08f;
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
    /// Creates a compact report describing how this mesh's source skeleton maps to Figura.
    /// The report is included in the exported ZIP only to make rig-offset issues diagnosable.
    /// </summary>
    public static object CreateRigDiagnosticReport(
        SkeletalMeshDto source,
        float unrealCentimetersToBlockbenchPixels = 32f / 180f,
        bool rotate180Degrees = true)
    {
        ArgumentNullException.ThrowIfNull(source);

        var bones = source.Bones;
        var boneAnchorIndices = BuildBoneAnchorMap(bones);
        var componentTransforms = BuildBoneComponentTransforms(bones);
        var inverseBindScales = BuildAnchorInverseBindScales(bones, boneAnchorIndices, componentTransforms);
        var targetAxisRotations = BuildAnchorTargetAxisRotations(
            bones, boneAnchorIndices, componentTransforms, rotate180Degrees);
        var targetVerticalScales = BuildAnchorTargetVerticalScales(
            bones, boneAnchorIndices, componentTransforms,
            unrealCentimetersToBlockbenchPixels, rotate180Degrees);
        var selectedBones = bones.Length == 0
            ? Enumerable.Repeat(-1, AnchorCount).ToArray()
            : Enumerable.Range(0, AnchorCount)
                .Select(anchor => FindAnchorBone(bones, boneAnchorIndices, anchor))
                .ToArray();
        var lod = source.LODs.FirstOrDefault(candidate => !candidate.IsNanite)
            ?? source.LODs.FirstOrDefault();

        var dominantVertexCounts = new int[AnchorCount];
        var accumulatedWeights = new double[AnchorCount];
        var vertexWeights = new IReadOnlyList<AnchorWeight>[lod?.Vertices.Length ?? 0];

        for (var vertexIndex = 0; vertexIndex < vertexWeights.Length; vertexIndex++)
        {
            var weights = BuildVertexWeights(lod!.Vertices[vertexIndex].Influences, boneAnchorIndices);
            vertexWeights[vertexIndex] = weights;
            foreach (var weight in weights)
                accumulatedWeights[weight.AnchorIndex] += weight.Weight;

            var dominant = weights
                .OrderByDescending(weight => weight.Weight)
                .ThenBy(weight => weight.AnchorIndex)
                .FirstOrDefault();
            dominantVertexCounts[dominant.AnchorIndex]++;
        }

        var dominantTriangleCounts = new int[AnchorCount];
        if (lod is not null)
        {
            foreach (var section in lod.Sections)
            {
                if (section.FirstIndex < 0 ||
                    section.NumFaces < 0 ||
                    section.FirstIndex > lod.Indices.Length ||
                    section.NumFaces > (lod.Indices.Length - section.FirstIndex) / 3)
                    continue;

                for (var face = 0; face < section.NumFaces; face++)
                {
                    var offset = section.FirstIndex + face * 3;
                    var a = CheckedIndex(lod.Indices[offset], lod.Vertices.Length, source.Name);
                    var b = CheckedIndex(lod.Indices[offset + 1], lod.Vertices.Length, source.Name);
                    var d = CheckedIndex(lod.Indices[offset + 2], lod.Vertices.Length, source.Name);
                    dominantTriangleCounts[DominantFaceAnchor(
                        vertexWeights[a],
                        vertexWeights[b],
                        vertexWeights[d])]++;
                }
            }
        }

        var selectedIndices = selectedBones.Where(index => index >= 0).ToHashSet();
        var boneDiagnostics = Enumerable.Range(0, bones.Length).Select(index =>
        {
            var bone = bones[index];
            var local = bone.Transform;
            var component = componentTransforms[index];
            var anchor = boneAnchorIndices[index];
            var mappedRotation = ConvertRotation(component.Rotation, rotate180Degrees);

            return new
            {
                index,
                name = bone.Name,
                parentIndex = bone.ParentIndex,
                mappedAnchor = ParentTypeForAnchor(anchor),
                selectedAsAnchor = selectedIndices.Contains(index),
                localTranslation = new[] { local.Translation.X, local.Translation.Y, local.Translation.Z },
                localRotation = new[] { local.Rotation.X, local.Rotation.Y, local.Rotation.Z, local.Rotation.W },
                localScale = new[] { local.Scale3D.X, local.Scale3D.Y, local.Scale3D.Z },
                componentTranslation = new[] { component.Translation.X, component.Translation.Y, component.Translation.Z },
                convertedComponentPivot = ToArray(ConvertPosition(
                    component.Translation,
                    unrealCentimetersToBlockbenchPixels,
                    rotate180Degrees)),
                componentRotation = new[] { component.Rotation.X, component.Rotation.Y, component.Rotation.Z, component.Rotation.W },
                convertedComponentRotation = new[] { mappedRotation.X, mappedRotation.Y, mappedRotation.Z, mappedRotation.W },
                componentScale = new[] { component.Scale3D.X, component.Scale3D.Y, component.Scale3D.Z }
            };
        }).ToArray();

        var anchorDiagnostics = Enumerable.Range(0, AnchorCount).Select(anchor =>
        {
            var selected = selectedBones[anchor];
            var hasSelectedBone = selected >= 0 && selected < componentTransforms.Length;
            var component = hasSelectedBone ? componentTransforms[selected] : FTransform.Identity;
            var sourcePivot = hasSelectedBone
                ? ConvertPosition(component.Translation, unrealCentimetersToBlockbenchPixels, rotate180Degrees)
                : Vector3.Zero;
            var targetPivot = BuildAnchorTargetPivots()[anchor];

            return new
            {
                parentType = ParentTypeForAnchor(anchor),
                selectedBoneIndex = selected,
                selectedBoneName = hasSelectedBone ? bones[selected].Name : null,
                selectedBoneParentIndex = hasSelectedBone ? bones[selected].ParentIndex : -1,
                sourcePivot = ToArray(sourcePivot),
                targetPivot = ToArray(targetPivot),
                convertedComponentRotation = ToArray(ConvertRotation(component.Rotation, rotate180Degrees)),
                targetAxisRotation = ToArray(targetAxisRotations[anchor]),
                inverseBindScale = ToArray(inverseBindScales[anchor]),
                targetVerticalScale = targetVerticalScales[anchor],
                dominantVertexCount = dominantVertexCounts[anchor],
                accumulatedVertexWeight = accumulatedWeights[anchor],
                dominantTriangleCount = dominantTriangleCounts[anchor]
            };
        }).ToArray();

        return new
        {
            schemaVersion = 1,
            meshName = source.Name,
            boneCount = bones.Length,
            vertexCount = lod?.Vertices.Length ?? 0,
            sectionCount = lod?.Sections.Length ?? 0,
            scale = unrealCentimetersToBlockbenchPixels,
            targetCrossSectionScale = TargetCrossSectionScale,
            rotate180Degrees,
            anchors = anchorDiagnostics,
            bones = boneDiagnostics
        };
    }

    private static float[] ToArray(Vector3 value) => [value.X, value.Y, value.Z];

    private static float[] ToArray(Quaternion value) => [value.X, value.Y, value.Z, value.W];

    private static Quaternion ConvertRotation(FQuat rotation, bool rotate180Degrees)
    {
        // Unreal uses +X forward, +Y right, +Z up. Figura/Blockbench use
        // -Z forward, +X right, +Y up. The reflected coordinate basis transforms
        // quaternion vector components with det(P) * P.
        var converted = new Quaternion(
            rotate180Degrees ? -rotation.Y : rotation.Y,
            -rotation.Z,
            rotate180Degrees ? rotation.X : -rotation.X,
            rotation.W);

        var lengthSquared = converted.LengthSquared();
        if (!float.IsFinite(lengthSquared) || lengthSquared <= 1e-12f)
            return Quaternion.Identity;

        return Quaternion.Normalize(converted);
    }

    /// <summary>
    /// Exports the untouched Run-32-style assembled mesh and retains six-joint
    /// weights for Figura's live Lua vertex skinning. Geometry is not pre-retargeted
    /// or split into separate rigid arm/leg/head meshes.
    /// </summary>
    public static FiguraAvatarWriter.MeshPart ConvertRuntimeSkinned(
        SkeletalMeshDto source,
        string name,
        EFortCustomPartType partType,
        Func<int, int>? textureIndexResolver = null,
        Func<int, int>? uvSetResolver = null,
        Func<int, Vector2, Vector2>? remapUv = null,
        float unrealCentimetersToBlockbenchPixels = 32f / 180f,
        bool flipV = false,
        bool reverseWinding = true)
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
        var fallbackAnchor = FallbackAnchorForPartType(partType);
        var vertices = new List<Vector3>(lod.Vertices.Length);
        var runtimeWeights = new List<float[]>(lod.Vertices.Length);

        foreach (var vertex in lod.Vertices)
        {
            // This is the coordinate basis used by the better-assembled Run 32
            // reference export: Unreal Z becomes Blockbench Y; X and Y keep
            // their original horizontal/depth ordering.
            var position = new Vector3(
                (float)vertex.Position.X,
                (float)vertex.Position.Z,
                (float)vertex.Position.Y) * unrealCentimetersToBlockbenchPixels;

            if (!float.IsFinite(position.X) ||
                !float.IsFinite(position.Y) ||
                !float.IsFinite(position.Z))
                throw new InvalidOperationException(
                    $"Skeletal mesh '{source.Name}' contains a non-finite vertex.");

            vertices.Add(position);

            var weights = new float[AnchorCount];
            foreach (var influence in vertex.Influences)
            {
                if (influence.Bone < 0 ||
                    influence.Bone >= boneAnchorIndices.Length ||
                    !float.IsFinite(influence.Weight) ||
                    influence.Weight <= 0f)
                    continue;

                weights[boneAnchorIndices[influence.Bone]] += influence.Weight;
            }

            var total = weights.Sum();
            if (!float.IsFinite(total) || total <= 1e-6f)
            {
                weights[fallbackAnchor] = 1f;
            }
            else
            {
                for (var anchor = 0; anchor < weights.Length; anchor++)
                    weights[anchor] /= total;
            }

            runtimeWeights.Add(weights);
        }

        var faces = new List<FiguraAvatarWriter.MeshFace>();
        foreach (var section in lod.Sections)
        {
            if (section.NumFaces <= 0)
                continue;

            if (section.FirstIndex < 0 ||
                section.FirstIndex > lod.Indices.Length ||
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
                var offset = section.FirstIndex + faceIndex * 3;
                var a = CheckedIndex(lod.Indices[offset], lod.Vertices.Length, source.Name);
                var b = CheckedIndex(lod.Indices[offset + 1], lod.Vertices.Length, source.Name);
                var d = CheckedIndex(lod.Indices[offset + 2], lod.Vertices.Length, source.Name);

                var uvA = ConvertRuntimeUv(a, uvSet, section.MaterialIndex);
                var uvB = ConvertRuntimeUv(b, uvSet, section.MaterialIndex);
                var uvC = ConvertRuntimeUv(d, uvSet, section.MaterialIndex);

                var indices = reverseWinding ? new[] { a, d, b } : new[] { a, b, d };
                var uvs = reverseWinding ? new[] { uvA, uvC, uvB } : new[] { uvA, uvB, uvC };
                faces.Add(new FiguraAvatarWriter.MeshFace(indices, uvs, textureIndex));
            }
        }

        if (faces.Count == 0)
            throw new InvalidOperationException(
                $"Skeletal mesh '{source.Name}' has no triangles in its selected LOD.");

        return new FiguraAvatarWriter.MeshPart(
            Name: name,
            ParentType: "SkinMesh",
            Vertices: vertices,
            Faces: faces,
            RuntimeVertexWeights: runtimeWeights);

        Vector2 ConvertRuntimeUv(int vertexIndex, int selectedUvSet, int materialIndex)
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

    private static int FallbackAnchorForPartType(EFortCustomPartType partType) => partType switch
    {
        EFortCustomPartType.Head or EFortCustomPartType.Face or EFortCustomPartType.Hat => HeadAnchor,
        _ => BodyAnchor
    };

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
        var inverseBindScales = BuildAnchorInverseBindScales(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms);
        var targetPivots = BuildAnchorTargetPivots();
        var targetAxisRotations = BuildAnchorTargetAxisRotations(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms,
            rotate180Degrees);
        var targetVerticalScales = BuildAnchorTargetVerticalScales(
            source.Bones,
            boneAnchorIndices,
            boneComponentTransforms,
            unrealCentimetersToBlockbenchPixels,
            rotate180Degrees);

        // Retarget each vertex once using its complete source influence set.
        // The resulting neutral-pose position is shared by every triangle that
        // references this vertex, so triangles split across Figura parent types
        // cannot open gaps in the bind pose.
        var retargetedVertices = new Vector3[lod.Vertices.Length];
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
            retargetedVertices[vertexIndex] = RetargetWeightedVertex(
                sourcePosition,
                weights,
                sourcePivots,
                inverseBindRotations,
                inverseBindScales,
                targetAxisRotations,
                targetVerticalScales,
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

                var localA = GetOrAddVertex(builder, a, retargetedVertices);
                var localB = GetOrAddVertex(builder, b, retargetedVertices);
                var localC = GetOrAddVertex(builder, c, retargetedVertices);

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
        IReadOnlyList<Vector3> retargetedVertices)
    {
        if (builder.SourceToLocalVertex.TryGetValue(sourceIndex, out var existing))
            return existing;

        var position = retargetedVertices[sourceIndex];
        var localIndex = builder.Vertices.Count;
        builder.Vertices.Add(position);
        builder.SourceToLocalVertex.Add(sourceIndex, localIndex);
        return localIndex;
    }

    private static Vector3 RetargetWeightedVertex(
        Vector3 sourcePosition,
        IReadOnlyList<AnchorWeight> weights,
        IReadOnlyList<Vector3> sourcePivots,
        IReadOnlyList<Quaternion> inverseBindRotations,
        IReadOnlyList<Vector3> inverseBindScales,
        IReadOnlyList<Quaternion> targetAxisRotations,
        IReadOnlyList<float> targetVerticalScales,
        IReadOnlyList<Vector3> targetPivots)
    {
        var result = Vector3.Zero;
        var totalWeight = 0f;

        foreach (var weight in weights)
        {
            if (weight.AnchorIndex < 0 ||
                weight.AnchorIndex >= AnchorCount ||
                !float.IsFinite(weight.Weight) ||
                weight.Weight <= 0f)
                continue;

            var anchor = weight.AnchorIndex;
            var relativeToSourcePivot = sourcePosition - sourcePivots[anchor];
            var sourceLocalPosition = Vector3.Transform(
                relativeToSourcePivot,
                inverseBindRotations[anchor]);
            sourceLocalPosition *= inverseBindScales[anchor];

            var targetPosition = targetPivots[anchor] +
                Vector3.Transform(sourceLocalPosition, targetAxisRotations[anchor]);

            // Keep the hip joint fixed while fitting the Fortnite shin/boot length
            // to Minecraft's 12-unit leg. Other anchors retain their native scale.
            var targetDelta = targetPosition - targetPivots[anchor];
            targetDelta.X *= TargetCrossSectionScale;
            targetDelta.Z *= TargetCrossSectionScale;
            targetDelta.Y *= targetVerticalScales[anchor];
            targetPosition = targetPivots[anchor] + targetDelta;

            result += targetPosition * weight.Weight;
            totalWeight += weight.Weight;
        }

        if (totalWeight <= 1e-6f)
        {
            var anchor = BodyAnchor;
            var sourceLocalPosition = Vector3.Transform(
                sourcePosition - sourcePivots[anchor],
                inverseBindRotations[anchor]) * inverseBindScales[anchor];
            var fallbackDelta = Vector3.Transform(sourceLocalPosition, targetAxisRotations[anchor]);
            fallbackDelta.X *= TargetCrossSectionScale;
            fallbackDelta.Z *= TargetCrossSectionScale;
            fallbackDelta.Y *= targetVerticalScales[anchor];
            result = targetPivots[anchor] + fallbackDelta;
        }
        else if (MathF.Abs(totalWeight - 1f) > 1e-4f)
        {
            result /= totalWeight;
        }

        if (!float.IsFinite(result.X) ||
            !float.IsFinite(result.Y) ||
            !float.IsFinite(result.Z))
            throw new InvalidOperationException("Weighted skinning retarget produced a non-finite vertex position.");

        return result;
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

    private static bool IsNeckBoneName(string value)
    {
        var tokens = value.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(token =>
            token.Equals("neck", StringComparison.Ordinal) ||
            (token.StartsWith("neck", StringComparison.Ordinal) &&
             token.Length > 4 &&
             token.Skip(4).All(char.IsDigit)));
    }

    private static int ClassifyBoneName(string name)
    {
        var value = name.ToLowerInvariant();
        var tokens = value.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var left = value.Contains("left", StringComparison.Ordinal) ||
                   tokens.Any(token => token is "l" or "lf");
        var right = value.Contains("right", StringComparison.Ordinal) ||
                    tokens.Any(token => token is "r" or "rt");

        // Real neck joints belong with the torso. Token matching avoids
        // classifying "necklace" accessory bones as head/neck geometry.
        if (IsNeckBoneName(value))
            return BodyAnchor;

        if (value.Contains("head", StringComparison.Ordinal) ||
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
            var converted = ConvertRotation(componentTransforms[selected].Rotation, rotate180Degrees);
            rotations[anchor] = Quaternion.Inverse(converted);
        }

        return rotations;
    }

    private static Vector3[] BuildAnchorInverseBindScales(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms)
    {
        var inverseScales = new Vector3[AnchorCount];
        Array.Fill(inverseScales, Vector3.One);
        if (bones.Count == 0)
            return inverseScales;

        for (var anchor = 0; anchor < AnchorCount; anchor++)
        {
            var selected = FindAnchorBone(bones, boneAnchorIndices, anchor);
            var sourceScale = componentTransforms[selected].Scale3D;
            var convertedScale = new Vector3(sourceScale.Y, sourceScale.Z, sourceScale.X);
            inverseScales[anchor] = new Vector3(
                SafeReciprocal(convertedScale.X),
                SafeReciprocal(convertedScale.Y),
                SafeReciprocal(convertedScale.Z));
        }

        return inverseScales;

        static float SafeReciprocal(float value) =>
            float.IsFinite(value) && MathF.Abs(value) > 1e-8f ? 1f / value : 1f;
    }

    private static Vector3[] BuildAnchorTargetPivots()
    {
        return
        [
            new Vector3(0f, 12f, 0f), // Fortnite pelvis -> Minecraft waist/hip
            new Vector3(0f, 28f, 0f), // Fortnite head joint -> vanilla head center
            ParentTypeOrigin("RightArm"),
            ParentTypeOrigin("LeftArm"),
            ParentTypeOrigin("RightLeg"),
            ParentTypeOrigin("LeftLeg")
        ];
    }

    private static Quaternion[] BuildAnchorTargetAxisRotations(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms,
        bool rotate180Degrees)
    {
        var rotations = new Quaternion[AnchorCount];
        Array.Fill(rotations, Quaternion.Identity);

        static float SafeReciprocal(float value) =>
            float.IsFinite(value) && MathF.Abs(value) > 1e-8f ? 1f / value : 1f;

        for (var anchor = 0; anchor < AnchorCount; anchor++)
        {
            var selected = FindAnchorBone(bones, boneAnchorIndices, anchor);
            if (selected < 0 || selected >= componentTransforms.Count)
                continue;

            var sourceBoneRotation = ConvertRotation(
                componentTransforms[selected].Rotation,
                rotate180Degrees);
            var inverseSourceBoneRotation = Quaternion.Inverse(sourceBoneRotation);

            // Unreal characters face +X. Convert that world-space direction into
            // the selected Fortnite bone's local reference frame. The converted
            // direction now maps to Figura's -Z forward axis.
            var sourceWorldForward = ConvertDirection(new FVector(1f, 0f, 0f), rotate180Degrees);
            var sourceForward = Vector3.Transform(sourceWorldForward, inverseSourceBoneRotation);

            if (anchor == HeadAnchor)
            {
                // Determine the head's local up direction from its actual
                // component rotation instead of assuming a fixed bone-local axis.
                var sourceUp = Vector3.Transform(Vector3.UnitY, inverseSourceBoneRotation);
                rotations[anchor] = AlignJointFrame(
                    sourceUp,
                    Vector3.UnitY,
                    sourceForward,
                    -Vector3.UnitZ);
                continue;
            }

            var child = FindAnchorChild(bones, boneAnchorIndices, selected, anchor);
            if (child < 0)
                continue;

            // Both the child-to-parent direction and the forward vector must be
            // expressed in the selected bone's local frame. The raw child local
            // translation is parent-space, so derive the direction from component
            // pivots and inverse-transform it by the selected bone rotation.
            var childWorldDelta = componentTransforms[child].Translation -
                                  componentTransforms[selected].Translation;
            var convertedChildDelta = ConvertDirection(childWorldDelta, rotate180Degrees);
            var sourceLongAxis = Vector3.Transform(convertedChildDelta, inverseSourceBoneRotation);
            var sourceBoneScale = componentTransforms[selected].Scale3D;
            var convertedSourceBoneScale = new Vector3(
                sourceBoneScale.Y, sourceBoneScale.Z, sourceBoneScale.X);
            sourceLongAxis *= new Vector3(
                SafeReciprocal(convertedSourceBoneScale.X),
                SafeReciprocal(convertedSourceBoneScale.Y),
                SafeReciprocal(convertedSourceBoneScale.Z));

            if (anchor == BodyAnchor)
            {
                // Preserve both the pelvis-to-spine axis and the Fortnite
                // skeleton's forward direction when aligning the torso.
                rotations[anchor] = AlignJointFrame(
                    sourceLongAxis,
                    Vector3.UnitY,
                    sourceForward,
                    -Vector3.UnitZ);
                continue;
            }

            // Minecraft player arms and legs hang along -Y. Align the second
            // axis as well, so the front of all four limbs faces consistently.
            // This replaces the old side-specific half-turn guesses.
            rotations[anchor] = AlignJointFrame(
                sourceLongAxis,
                -Vector3.UnitY,
                sourceForward,
                -Vector3.UnitZ);
        }

        return rotations;
    }

    private static Quaternion AlignJointFrame(
        Vector3 sourcePrimary,
        Vector3 targetPrimary,
        Vector3 sourceForward,
        Vector3 targetForward)
    {
        if (sourcePrimary.LengthSquared() <= 1e-8f ||
            targetPrimary.LengthSquared() <= 1e-8f)
            return Quaternion.Identity;

        sourcePrimary = Vector3.Normalize(sourcePrimary);
        targetPrimary = Vector3.Normalize(targetPrimary);

        var primaryAlignment = RotationBetween(sourcePrimary, targetPrimary);
        var alignedForward = Vector3.Transform(sourceForward, primaryAlignment);
        alignedForward -= targetPrimary * Vector3.Dot(alignedForward, targetPrimary);
        targetForward -= targetPrimary * Vector3.Dot(targetForward, targetPrimary);

        if (alignedForward.LengthSquared() <= 1e-8f ||
            targetForward.LengthSquared() <= 1e-8f)
            return primaryAlignment;

        alignedForward = Vector3.Normalize(alignedForward);
        targetForward = Vector3.Normalize(targetForward);

        var sin = Vector3.Dot(targetPrimary, Vector3.Cross(alignedForward, targetForward));
        var cos = Math.Clamp(Vector3.Dot(alignedForward, targetForward), -1f, 1f);
        var twistAngle = MathF.Atan2(sin, cos);
        var twist = Quaternion.CreateFromAxisAngle(targetPrimary, twistAngle);
        return Quaternion.Normalize(twist * primaryAlignment);
    }

    private static float[] BuildAnchorTargetVerticalScales(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        IReadOnlyList<FTransform> componentTransforms,
        float unrealCentimetersToBlockbenchPixels,
        bool rotate180Degrees)
    {
        var scales = new float[AnchorCount];
        Array.Fill(scales, 1f);

        if (bones.Count == 0)
            return scales;

        foreach (var anchor in new[] { RightLegAnchor, LeftLegAnchor })
        {
            var thigh = FindAnchorBone(bones, boneAnchorIndices, anchor);
            var side = anchor == RightLegAnchor ? "_r" : "_l";
            var foot = Enumerable.Range(0, bones.Count)
                .Where(index =>
                    boneAnchorIndices[index] == anchor &&
                    bones[index].Name.Contains("foot" + side, StringComparison.OrdinalIgnoreCase) &&
                    !bones[index].Name.Contains("ik_", StringComparison.OrdinalIgnoreCase))
                .OrderBy(index => bones[index].Name.Contains("ball", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .FirstOrDefault(-1);

            if (thigh < 0 || thigh >= componentTransforms.Count ||
                foot < 0 || foot >= componentTransforms.Count)
                continue;

            var thighPosition = ConvertPosition(
                componentTransforms[thigh].Translation,
                unrealCentimetersToBlockbenchPixels,
                rotate180Degrees);
            var footPosition = ConvertPosition(
                componentTransforms[foot].Translation,
                unrealCentimetersToBlockbenchPixels,
                rotate180Degrees);
            var boneLength = MathF.Abs(thighPosition.Y - footPosition.Y);

            // Add a small allowance for the shoe/sole extending below the foot pivot.
            // Scale only downward when a source leg would pass below Minecraft Y=0.
            if (float.IsFinite(boneLength) && boneLength > 1e-4f)
                scales[anchor] = Math.Clamp(12f / (boneLength + 1.5f), 0.60f, 1f);
        }

        return scales;
    }

    private static int FindAnchorChild(
        IReadOnlyList<MeshBoneDto> bones,
        IReadOnlyList<int> boneAnchorIndices,
        int parentBoneIndex,
        int anchor)
    {
        if (parentBoneIndex < 0 || parentBoneIndex >= bones.Count)
            return -1;

        var candidates = Enumerable.Range(0, bones.Count)
            .Where(index => bones[index].ParentIndex == parentBoneIndex &&
                            boneAnchorIndices[index] == anchor &&
                            bones[index].Transform.Translation.SizeSquared() > 1e-4f)
            .ToArray();

        return candidates
            .OrderBy(index => bones[index].Name.Contains("calf", StringComparison.OrdinalIgnoreCase) ? 0 :
                              bones[index].Name.Contains("lowerarm", StringComparison.OrdinalIgnoreCase) ? 0 :
                              bones[index].Name.Contains("spine", StringComparison.OrdinalIgnoreCase) ? 0 : 10)
            .ThenBy(index => index)
            .FirstOrDefault(-1);
    }

    private static Vector3 ConvertDirection(FVector direction, bool rotate180Degrees)
    {
        var converted = new Vector3(-direction.Y, direction.Z, direction.X);
        if (rotate180Degrees)
        {
            converted.X = -converted.X;
            converted.Z = -converted.Z;
        }

        return converted;
    }

    private static Quaternion RotationBetween(Vector3 from, Vector3 to)
    {
        if (from.LengthSquared() <= 1e-8f || to.LengthSquared() <= 1e-8f)
            return Quaternion.Identity;

        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);
        var dot = Math.Clamp(Vector3.Dot(from, to), -1f, 1f);

        if (dot >= 1f - 1e-6f)
            return Quaternion.Identity;

        if (dot <= -1f + 1e-6f)
        {
            var axis = Vector3.Cross(from, Vector3.UnitZ);
            if (axis.LengthSquared() <= 1e-6f)
                axis = Vector3.Cross(from, Vector3.UnitX);
            return Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), MathF.PI);
        }

        var cross = Vector3.Cross(from, to);
        var result = new Quaternion(cross, 1f + dot);
        return Quaternion.Normalize(result);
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
        "RightArm" => new Vector3(-5f, 22f, 0f),
        "LeftArm" => new Vector3(5f, 22f, 0f),
        "RightLeg" => new Vector3(-1.9f, 12f, 0f),
        "LeftLeg" => new Vector3(1.9f, 12f, 0f),
        _ => Vector3.Zero
    };

    private static Vector3 ConvertPosition(FVector position, float scale, bool rotate180Degrees)
    {
        // Unreal: +X forward, +Y right, +Z up.
        // Figura/Blockbench: -Z forward, +X right, +Y up.
        var converted = new Vector3(-position.Y, position.Z, position.X);
        if (rotate180Degrees)
        {
            converted.X = -converted.X;
            converted.Z = -converted.Z;
        }

        return converted * scale;
    }
}
