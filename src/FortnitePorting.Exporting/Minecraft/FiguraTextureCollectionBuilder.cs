using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Objects.Core.Math;
using SkiaSharp;

namespace FortnitePorting.Exporting.Minecraft;

/// <summary>
/// Retains each material's full-resolution diffuse texture as its own PNG.
/// No atlas packing, dimension cap, downscaling, or lossy image encoding is used.
/// </summary>
public sealed class FiguraTextureCollectionBuilder : IDisposable
{
    private readonly Dictionary<string, SKBitmap> _textures = new(StringComparer.Ordinal);
    private TextureCollectionResult? _result;
    private bool _disposed;

    public sealed record TextureReference(int Index, int Width, int Height);

    public sealed class TextureCollectionResult
    {
        private readonly IReadOnlyDictionary<string, TextureReference> _references;

        internal TextureCollectionResult(
            IReadOnlyList<FiguraAvatarWriter.TextureAsset> textures,
            IReadOnlyDictionary<string, TextureReference> references)
        {
            Textures = textures;
            _references = references;
        }

        public IReadOnlyList<FiguraAvatarWriter.TextureAsset> Textures { get; }

        public TextureReference Get(string key) =>
            _references.TryGetValue(key, out var reference)
                ? reference
                : throw new KeyNotFoundException($"Figura texture collection does not contain '{key}'.");
    }

    public void AddTexture(string key, SKBitmap bitmap)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(bitmap);

        if (bitmap.Width <= 0 || bitmap.Height <= 0)
        {
            bitmap.Dispose();
            throw new InvalidDataException($"Texture '{key}' has invalid dimensions.");
        }

        if (_textures.ContainsKey(key))
        {
            bitmap.Dispose();
            return;
        }

        _textures.Add(key, bitmap);
        _result = null;
    }

    public void AddSolidColor(string key, FLinearColor? color)
    {
        var c = color?.ToFColor(true) ?? new FColor(255, 255, 255, 255);
        var skColor = new SKColor(c.R, c.G, c.B, c.A);
        var bitmap = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(skColor);
        AddTexture(key, bitmap);
    }

    public TextureCollectionResult Build()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_result is not null)
            return _result;

        if (_textures.Count == 0)
            AddSolidColor("__default", null);

        var assets = new List<FiguraAvatarWriter.TextureAsset>(_textures.Count);
        var references = new Dictionary<string, TextureReference>(_textures.Count, StringComparer.Ordinal);
        var index = 0;

        foreach (var pair in _textures)
        {
            using var image = SKImage.FromBitmap(pair.Value);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null)
                throw new InvalidDataException($"SkiaSharp failed to encode texture '{pair.Key}' as PNG.");

            var png = data.ToArray();
            var fileName = $"fortnite_material_{index:D4}.png";
            var texture = new FiguraAvatarWriter.TextureAsset(
                Name: $"Fortnite Material {index:D4}",
                EntryPath: $"textures/{fileName}",
                RelativePath: $"../textures/{fileName}",
                Width: pair.Value.Width,
                Height: pair.Value.Height,
                Png: png);

            assets.Add(texture);
            references.Add(pair.Key, new TextureReference(index, pair.Value.Width, pair.Value.Height));
            index++;
        }

        foreach (var bitmap in _textures.Values)
            bitmap.Dispose();

        _textures.Clear();
        _result = new TextureCollectionResult(assets, references);
        return _result;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        foreach (var bitmap in _textures.Values)
            bitmap.Dispose();

        _textures.Clear();
        _result = null;
    }
}
