using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using CUE4Parse_Conversion.Dto;
using CUE4Parse_Conversion.Options;
using CUE4Parse_Conversion.Textures;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Assets.Objects;
using CUE4Parse.UE4.Objects.Core.Math;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.Utils;
using FortnitePorting.CUE4Parse.Extensions;
using FortnitePorting.CUE4Parse.Models.Fortnite.Enums;
using FortnitePorting.Exporting.Minecraft;
using FortnitePorting.Exporting.Models;
using Serilog;

namespace FortnitePorting.Exporting.Context;

public partial class ExportContext
{
    /// <summary>
    /// Exports a Fortnite Outfit as a local Figura avatar ZIP.
    ///
    /// Mesh DTOs are parsed twice to avoid holding all skeletal-mesh LOD data
    /// simultaneously: pass one extracts full-resolution material textures,
    /// pass two writes the highest-detail non-Nanite LOD and material-specific UVs.
    /// </summary>
    public void ExportFiguraOutfit(UObject outfit, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(outfit);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var characterParts = ResolveOutfitParts(outfit);
        var figuraOptions = CreateFiguraExportOptions();
        var descriptors = new List<FiguraPartDescriptor>();

        using var textureBuilder = new FiguraTextureCollectionBuilder();

        for (var partIndex = 0; partIndex < characterParts.Length; partIndex++)
        {
            CancellationToken.ThrowIfCancellationRequested();

            var characterPart = characterParts[partIndex];
            var skeletalMesh = characterPart.GetOrDefault<USkeletalMesh?>("SkeletalMesh");
            if (skeletalMesh is null)
                continue;

            var type = characterPart.GetEnumOrDefault("CharacterPartType", EFortCustomPartType.Head);
            var meshKey = $"{skeletalMesh.GetPathName()}::{partIndex}";
            var slotKeys = new Dictionary<int, string>();
            var slotUvSets = new Dictionary<int, int>();

            using (var dto = new SkeletalMeshDto(skeletalMesh, figuraOptions))
            {
                var sourceLod = dto.LODs.FirstOrDefault(candidate => !candidate.IsNanite)
                    ?? dto.LODs.FirstOrDefault();
                var numTexCoords = sourceLod is null ? 1 : sourceLod.ExtraUvs.Length + 1;

                for (var slot = 0; slot < dto.Materials.Length; slot++)
                {
                    var key = $"{meshKey}::material::{slot}";
                    var textureSetName = $"FortniteMaterial_{partIndex:D3}_{slot:D2}";
                    var material = ResolveMaterial(dto.Materials[slot].Material);
                    material = ResolveMaterialOverride(characterPart, slot) ?? material;

                    slotUvSets[slot] = AddMaterialTextures(
                        textureBuilder,
                        key,
                        textureSetName,
                        material,
                        figuraOptions,
                        numTexCoords);
                    slotKeys[slot] = $"{key}::diffuse";
                }
            }

            var defaultKey = $"{meshKey}::default";
            textureBuilder.AddSolidColor(defaultKey, null);

            descriptors.Add(new FiguraPartDescriptor(
                DisplayName: $"{outfit.Name}_{type}_{partIndex}",
                Mesh: skeletalMesh,
                PartType: type,
                MaterialKeys: slotKeys,
                MaterialUvSets: slotUvSets,
                DefaultMaterialKey: defaultKey));
        }

        if (descriptors.Count == 0)
            throw new InvalidOperationException($"Outfit '{outfit.Name}' did not contain any exportable skeletal meshes.");

        var textureCollection = textureBuilder.Build();
        var outputParts = new List<FiguraAvatarWriter.MeshPart>(descriptors.Count);
        var rigDiagnostics = new List<object>(descriptors.Count);

        foreach (var descriptor in descriptors)
        {
            CancellationToken.ThrowIfCancellationRequested();

            using var dto = new SkeletalMeshDto(descriptor.Mesh, figuraOptions);

            FiguraTextureCollectionBuilder.TextureReference ResolveTexture(int materialIndex)
            {
                var key = descriptor.MaterialKeys.TryGetValue(materialIndex, out var selectedKey)
                    ? selectedKey
                    : descriptor.DefaultMaterialKey;

                return textureCollection.Get(key);
            }

            int ResolveUvSet(int materialIndex) =>
                descriptor.MaterialUvSets.TryGetValue(materialIndex, out var selectedUvSet)
                    ? selectedUvSet
                    : 0;

            var meshPart = FiguraMeshConverter.ConvertRuntimeSkinned(
                dto,
                descriptor.DisplayName,
                descriptor.PartType,
                textureIndexResolver: materialIndex => ResolveTexture(materialIndex).Index,
                uvSetResolver: ResolveUvSet,
                remapUv: (materialIndex, normalizedUv) =>
                {
                    var texture = ResolveTexture(materialIndex);
                    return new Vector2(
                        normalizedUv.X * texture.Width,
                        normalizedUv.Y * texture.Height);
                });

            outputParts.Add(meshPart);
            rigDiagnostics.Add(FiguraMeshConverter.CreateRigDiagnosticReport(dto));
        }

        var blockbenchModel = FiguraAvatarWriter.BuildBlockbenchModel(
            modelName: outfit.Name,
            textures: textureCollection.Textures,
            parts: outputParts);
        var diagnosticsJson = JsonSerializer.SerializeToUtf8Bytes(
            new
            {
                schemaVersion = 2,
                skinningMode = "runtime-weighted-six-joint",
                geometryBasis = "run32-zup-to-blockbench-yup",
                meshes = rigDiagnostics
            },
            new JsonSerializerOptions { WriteIndented = true });
        var runtimeScript = FiguraAvatarWriter.BuildRuntimeSkinningScript(
            outputParts,
            textureCollection.Textures);

        FiguraAvatarWriter.WriteAvatar(
            outputPath,
            avatarName: outfit.Name,
            blockbenchModel: blockbenchModel,
            textures: textureCollection.Textures,
            diagnosticsJson: diagnosticsJson,
            scriptLua: runtimeScript);
    }

    private ExportOptions CreateFiguraExportOptions()
    {
        // Do not inherit a user-selected reduced mesh quality for this target.
        // Figura receives the highest-detail non-Nanite LOD and PNG textures.
        return new ExportSettings
        {
            CompressionFormat = Meta.Settings.CompressionFormat,
            ImageFormat = EImageFormat.PNG,
            MeshFormat = Meta.Settings.MeshFormat,
            MeshQuality = EMeshQuality.All,
            ExportNanite = false
        }.CreateExportOptions();
    }

    private static UObject[] ResolveOutfitParts(UObject outfit)
    {
        var parts = outfit.GetOrDefault("BaseCharacterParts", Array.Empty<UObject>());
        if (parts.Length > 0)
            return parts;

        if (outfit.TryGetValue(out UObject heroDefinition, "HeroDefinition") &&
            heroDefinition.TryGetValue(out UObject[] specializations, "Specializations"))
        {
            var firstSpecialization = specializations.FirstOrDefault();
            if (firstSpecialization is not null)
                return firstSpecialization.GetOrDefault("CharacterParts", Array.Empty<UObject>());
        }

        return parts;
    }

    private static UMaterialInterface? ResolveMaterial(global::CUE4Parse.UE4.Objects.UObject.FPackageIndex? materialIndex)
    {
        if (materialIndex is { } index && index.TryLoad(out UMaterialInterface material))
            return material;

        return null;
    }

    private static UMaterialInterface? ResolveMaterialOverride(UObject characterPart, int slot)
    {
        var overrides = characterPart.GetOrDefault("MaterialOverrides", Array.Empty<FStructFallback>());
        foreach (var overrideData in overrides)
        {
            var overrideIndex = overrideData.GetOrDefault("MaterialOverrideIndex", -1);
            if (overrideIndex != slot)
                continue;

            var materialPath = overrideData.Get<FSoftObjectPath>("OverrideMaterial");
            if (materialPath.TryLoad(out UMaterialInterface material))
                return material;
        }

        return null;
    }

    private int AddMaterialTextures(
        FiguraTextureCollectionBuilder textures,
        string keyPrefix,
        string textureSetName,
        UMaterialInterface? material,
        ExportOptions exportOptions,
        int numTexCoords)
    {
        var parameters = new CMaterialParams2();
        material?.GetParams(parameters, EMaterialDepth.AllLayers);

        // CUE4Parse maps material texture parameters to the mesh UV channels.
        var diffuseNames = CMaterialParams2.Diffuse
            .Select(names => names.ToArray())
            .ToArray();
        diffuseNames[0] = diffuseNames[0]
            .Append(CMaterialParams2.FallbackDiffuse)
            .ToArray();

        var uvSet = 0;
        var uvWidth = 16;
        var uvHeight = 16;
        var diffuseKey = $"{keyPrefix}::diffuse";
        var hasDiffuse = false;
        var mappings = parameters.GetTextureMapping(Math.Max(1, numTexCoords), diffuseNames);
        if (mappings.Length > 0)
        {
            var mapping = mappings[0];
            if (mapping.UVSet >= 0 &&
                mapping.UVSet < numTexCoords &&
                mapping.UVSet < diffuseNames.Length &&
                mapping.Index >= 0 &&
                mapping.Index < diffuseNames[mapping.UVSet].Length &&
                parameters.TryGetTexture2d(out var diffuseTexture, diffuseNames[mapping.UVSet][mapping.Index]))
            {
                try
                {
                    var decoded = diffuseTexture.Decode(exportOptions);
                    if (decoded is not null)
                    {
                        var bitmap = decoded.ToSkBitmap();
                        uvWidth = bitmap.Width;
                        uvHeight = bitmap.Height;
                        textures.AddTexture(diffuseKey, bitmap, textureSetName, uvWidth, uvHeight);
                        uvSet = mapping.UVSet;
                        hasDiffuse = true;
                    }
                }
                catch (Exception exception)
                {
                    Log.Warning(exception, "Could not decode diffuse texture for Figura material {Material}; using its base-color tint", material?.Name ?? "Unknown");
                }
            }
        }

        if (!hasDiffuse)
        {
            FLinearColor? diffuseColor = null;
            if (parameters.TryGetLinearColor(out var color, CMaterialParams2.DiffuseColors[0]))
                diffuseColor = color;

            textures.AddSolidColor(diffuseKey, diffuseColor, textureSetName, uvWidth, uvHeight);
        }

        // Figura associates channels by the common texture name and suffix:
        // _n = normal, _s = specular, _e = emissive. Match their UV size to
        // the diffuse map so secondary channels can keep their own pixel sizes.
        AddOptionalMaterialTexture(
            textures, $"{keyPrefix}::normal", textureSetName + "_n",
            parameters, CMaterialParams2.Normals[0].Append(CMaterialParams2.FallbackNormals).ToArray(),
            exportOptions, uvWidth, uvHeight, material);
        AddOptionalMaterialTexture(
            textures, $"{keyPrefix}::specular", textureSetName + "_s",
            parameters, CMaterialParams2.SpecularMasks[0].Append(CMaterialParams2.FallbackSpecularMasks).ToArray(),
            exportOptions, uvWidth, uvHeight, material);
        AddOptionalMaterialTexture(
            textures, $"{keyPrefix}::emissive", textureSetName + "_e",
            parameters, CMaterialParams2.Emissive[0].Append(CMaterialParams2.FallbackEmissive).ToArray(),
            exportOptions, uvWidth, uvHeight, material);

        return uvSet;
    }

    private static void AddOptionalMaterialTexture(
        FiguraTextureCollectionBuilder textures,
        string key,
        string textureName,
        CMaterialParams2 parameters,
        string[] parameterNames,
        ExportOptions exportOptions,
        int uvWidth,
        int uvHeight,
        UMaterialInterface? material)
    {
        if (!parameters.TryGetTexture2d(out var sourceTexture, parameterNames))
            return;

        try
        {
            var decoded = sourceTexture.Decode(exportOptions);
            if (decoded is null)
                return;

            textures.AddTexture(
                key,
                decoded.ToSkBitmap(),
                textureName,
                uvWidth,
                uvHeight);
        }
        catch (Exception exception)
        {
            Log.Warning(
                exception,
                "Could not decode {TextureChannel} texture for Figura material {Material}",
                textureName,
                material?.Name ?? "Unknown");
        }
    }
    private sealed record FiguraPartDescriptor(
        string DisplayName,
        USkeletalMesh Mesh,
        EFortCustomPartType PartType,
        IReadOnlyDictionary<int, string> MaterialKeys,
        IReadOnlyDictionary<int, int> MaterialUvSets,
        string DefaultMaterialKey);
}
