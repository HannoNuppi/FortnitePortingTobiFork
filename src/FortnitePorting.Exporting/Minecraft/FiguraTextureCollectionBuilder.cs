using System;
using System.Collections.Generic;
using System.IO;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse.UE4.Objects.Core.Math;
using SkiaSharp;

namespace FortnitePorting.Exporting.Minecraft;

/// <summary>
/// Keeps each material's full-resolution diffuse map as an individual PNG.
/// Bitmaps are encoded to a temporary working directory as soon as they are
/// added, so a large outfit does not keep every decoded texture in RAM.
/// </summary>
public sealed class FiguraTextureCollectionBuilder : IDisposable
{
    private readonly Dictionary<string, StoredTexture> _textures = new(StringComparer.Ordinal);
    private readonly string _workingDirectory = Path.Combine(
        Path.GetTempPath(),
        "FortnitePorting-Figura",
        Guid.NewGuid().ToString("N"));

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

    /// <summary>
    /// Takes ownership of bitmap and disposes it on every code path.
    /// The stored PNG keeps the bitmap's full dimensions and pixel data losslessly.
    /// </summary>
    public void AddTexture(
        string key,
        SKBitmap bitmap,
        string? textureName = null,
        int? uvWidth = null,
        int? uvHeight = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(bitmap);

        try
        {
            if (bitmap.Width <= 0 || bitmap.Height <= 0)
                throw new InvalidDataException($"Texture '{key}' has invalid dimensions.");

            if (_textures.ContainsKey(key))
                return;

            var resolvedUvWidth = uvWidth ?? bitmap.Width;
            var resolvedUvHeight = uvHeight ?? bitmap.Height;
            if (resolvedUvWidth <= 0 || resolvedUvHeight <= 0)
                throw new InvalidDataException($"Texture '{key}' has invalid UV reference dimensions.");

            Directory.CreateDirectory(_workingDirectory);

            using var image = SKImage.FromBitmap(bitmap);
            using var data = image.Encode(SKEncodedImageFormat.Png, 100);
            if (data is null)
                throw new InvalidDataException($"SkiaSharp failed to encode texture '{key}' as PNG.");

            var index = _textures.Count;
            var filePath = Path.Combine(_workingDirectory, $"fortnite_material_{index:D4}.png");
            File.WriteAllBytes(filePath, data.ToArray());

            _textures.Add(key, new StoredTexture(
                filePath,
                textureName ?? $"Fortnite Material {index:D4}",
                bitmap.Width,
                bitmap.Height,
                resolvedUvWidth,
                resolvedUvHeight));
            _result = null;
        }
        finally
        {
            bitmap.Dispose();
        }
    }

    public void AddSolidColor(
        string key,
        FLinearColor? color,
        string? textureName = null,
        int? uvWidth = null,
        int? uvHeight = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var c = color?.ToFColor(true) ?? new FColor(255, 255, 255, 255);
        var skColor = new SKColor(c.R, c.G, c.B, c.A);
        var bitmap = new SKBitmap(16, 16, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        bitmap.Erase(skColor);
        AddTexture(key, bitmap, textureName, uvWidth, uvHeight);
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
            var fileName = $"fortnite_material_{index:D4}.png";
            var texture = new FiguraAvatarWriter.TextureAsset(
                Name: pair.Value.Name,
                EntryPath: $"textures/{fileName}",
                RelativePath: $"../textures/{fileName}",
                Width: pair.Value.Width,
                Height: pair.Value.Height,
                UvWidth: pair.Value.UvWidth,
                UvHeight: pair.Value.UvHeight,
                FilePath: pair.Value.FilePath);

            assets.Add(texture);
            references.Add(pair.Key, new TextureReference(index, pair.Value.Width, pair.Value.Height));
            index++;
        }

        _result = new TextureCollectionResult(assets, references);
        return _result;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _textures.Clear();
        _result = null;

        try
        {
            if (Directory.Exists(_workingDirectory))
                Directory.Delete(_workingDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup; the operating system can retry deletion later.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup; do not mask an otherwise successful export.
        }
    }

    private sealed record StoredTexture(
        string FilePath,
        string Name,
        int Width,
        int Height,
        int UvWidth,
        int UvHeight);
}
