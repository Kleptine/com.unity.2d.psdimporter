using System;
using System.Collections.Generic;
using System.IO;
using PDNWrapper;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using Unity.Collections;
using Unity.Psd;
using UnityEditor.AssetImporters;
using UnityEditor.U2D.Common;

namespace UnityEditor.U2D.PSD
{
    public partial class PSDImporter
    {
        // Imports the file and separates out all layers or groups that are named with OUT_, flattening them.
        private void ImportAsTextureSet(AssetImportContext ctx, Document doc)
        {
            // We don't have a main texture in this mode, but we still need a main object.
            // We can use a simple GameObject as the main asset.
            var textureSet = ScriptableObject.CreateInstance<TextureSet>();
            textureSet.DocumentSize = new Vector2(doc.width, doc.height);
            textureSet.name = Path.GetFileNameWithoutExtension(ctx.assetPath);
            ctx.AddObjectToAsset("Main", textureSet);
            ctx.SetMainObject(textureSet);

            Vector2Int documentSize = new Vector2Int(doc.width, doc.height);
            Vector2Int textureSize = m_padTextureSetToPowerOfTwo
                ? new Vector2Int(Mathf.NextPowerOfTwo(doc.width), Mathf.NextPowerOfTwo(doc.height))
                : documentSize;
            Rect layerDocumentRect = new Rect(0, 0, textureSize.x, textureSize.y);
            SpriteMetaData[] spriteMetaData = { new SpriteMetaData { rect = new Rect(0, 0, textureSize.x, textureSize.y) } };
            var generatedTextures = new List<GeneratedTexture>();

            // If we're not separating out layers, just flatten all.
            if (!m_separateOutLayers)
            {
                NativeArray<Color32> flattenedImage = new NativeArray<Color32>(doc.width * doc.height, Allocator.Persistent);
                try
                {
                    FlattenImageTask.Execute(m_ExtractData, ref flattenedImage, m_ImportHiddenLayers, documentSize);
                    flattenedImage = PadImageToSize(flattenedImage, documentSize, textureSize);
                    var textureWrapper = new ImportTextureWrapper(textureSize.x, textureSize.y, flattenedImage, spriteMetaData);
                    Texture2D flattenedTexture = textureWrapper.GetTexture(ctx, this);
                    Texture2D flattenedThumbnail = textureWrapper.GetThumbnail(ctx, this);
                    if (flattenedTexture == null)
                    {
                        throw new Exception("Failed to import the flattened texture of Photoshop document: " + ctx.assetPath);
                    }
                    generatedTextures.Add(new GeneratedTexture(textureSet.Layers, textureSet.name, flattenedTexture, flattenedThumbnail));
                    if (!ValidateTextureSetSize(ctx, generatedTextures))
                    {
                        DestroyGeneratedTextures(generatedTextures);
                        return;
                    }
                }
                finally
                {
                    if (flattenedImage.IsCreated)
                        flattenedImage.Dispose();
                }
                AddGeneratedTexturesToTextureSet(ctx, generatedTextures, layerDocumentRect);
                return;
            }

            // Use a helper to find all layers and groups that match the OUT or MASK prefix
            var layersToExport = FindExportableLayers(m_ExtractData);
            var layerNames = new HashSet<string>();

            foreach ((string layerType, PSDExtractLayerData layerData) in layersToExport)
            {
                NativeArray<Color32> imageData = default;

                try
                {
                    if (layerData.bitmapLayer.IsGroup)
                    {
                        // For a group, flatten it into a single image
                        imageData = new NativeArray<Color32>(doc.width * doc.height, Allocator.Persistent);
                        FlattenImageTask.Execute(layerData.children, ref imageData, m_ImportHiddenLayers, documentSize);
                    }
                    else
                    {
                        // For a single layer, just use its texture data
                        var layer = layerData.bitmapLayer;
                        if (layer.Surface.color.IsCreated && layer.Surface.color.Length > 0)
                        {
                            imageData = new NativeArray<Color32>(doc.width * doc.height, Allocator.Persistent);
                            FlattenImageTask.Execute(new []{ layerData }, ref imageData, m_ImportHiddenLayers, documentSize);
                        }
                    }

                    if (imageData.IsCreated && imageData.Length > 0)
                    {
                        imageData = PadImageToSize(imageData, documentSize, textureSize);
                        string textureName;
                        if (layerType == "OUT")
                        {
                            textureName = layerData.bitmapLayer.Name.Replace($"{layerType}_", "").Trim();

                            if (string.IsNullOrEmpty(textureName))
                            {
                                textureName = "Layer";
                                Debug.LogError(
                                    $"A layer has empty name [{layerData.bitmapLayer.Name}] which is invalid, using default name [{layerType}_Layer]",
                                    this);
                            }
                            if (layerNames.Contains(textureName))
                            {
                                Debug.LogError(
                                    $"More than one OUT_ layer with name: [{textureName}]. This is invalid. [{ctx.assetPath}]",
                                    this);
                            }
                        } else if (layerType == "MASK")
                        {
                            string maskName = layerData.bitmapLayer.Name.Replace($"{layerType}_", "").Trim();

                            if (string.IsNullOrEmpty(maskName))
                            {
                                maskName = "Layer";
                                Debug.LogError(
                                    $"A layer has empty name [{layerData.bitmapLayer.Name}] which is invalid, using default name [{layerType}_Layer]",
                                    this);
                            }

                            textureName = maskName + "_Mask";
                            if (layerNames.Contains(textureName))
                            {
                                Debug.LogError(
                                    $"More than one export layer with name: [{textureName}]. This is invalid. [{ctx.assetPath}]",
                                    this);
                            }
                        }
                        else
                        {
                            throw new Exception($"Unknown export layer type: {layerType}");
                        }
                        layerNames.Add(textureName);

                        // Generate the texture using the existing pipeline
                        Texture2D texture;
                        Texture2D thumbnail;
                        if (layerType == "OUT")
                        {
                            var textureWrapper = new ImportTextureWrapper(textureSize.x, textureSize.y, imageData, spriteMetaData);
                            texture = textureWrapper.GetTexture(ctx, this);
                            thumbnail = textureWrapper.GetThumbnail(ctx, this);
                        } else if (layerType == "MASK")
                        {
                            TextureImporterPlatformSettings platformSettings = TextureImporterUtilities.GetPlatformTextureSettings(ctx.selectedBuildTarget, in m_PlatformSettings);

                            TextureSettings textureSettings = m_TextureImporterSettings.ExtractTextureSettings();
                            textureSettings.assetPath = ctx.assetPath;
                            textureSettings.enablePostProcessor = true;
                            textureSettings.containsAlpha = true;
                            textureSettings.hdr = false;

                            TextureAlphaSettings textureAlphaSettings = m_TextureImporterSettings.ExtractTextureAlphaSettings();
                            TextureMipmapSettings textureMipmapSettings = m_TextureImporterSettings.ExtractTextureMipmapSettings();
                            TextureCubemapSettings textureCubemapSettings = m_TextureImporterSettings.ExtractTextureCubemapSettings();
                            TextureWrapSettings textureWrapSettings = m_TextureImporterSettings.ExtractTextureWrapSettings();
                            TextureGenerationOutput maskOutput = TextureGeneratorHelper.GenerateTextureSingleChannel(imageData, textureSize.x, textureSize.y,
                                textureSettings, platformSettings, textureAlphaSettings, textureMipmapSettings,
                                textureCubemapSettings, textureWrapSettings);
                            texture = maskOutput.texture;
                            thumbnail = maskOutput.thumbNail;
                        }
                        else
                        {
                            throw new Exception("Unknown export layer type: " + layerType);
                        }

                        if (texture == null)
                        {
                            throw new Exception("Failed to import texture for photoshop layer: " + layerData.bitmapLayer.Name);
                        }

                        List<TextureSet.Layer> destinationLayers = layerType == "OUT" ? textureSet.Layers : textureSet.Masks;
                        generatedTextures.Add(new GeneratedTexture(destinationLayers, textureName, texture, thumbnail));
                        if (!ValidateTextureSetSize(ctx, generatedTextures))
                        {
                            DestroyGeneratedTextures(generatedTextures);
                            return;
                        }
                    }
                }
                finally
                {
                    if(imageData.IsCreated)
                        imageData.Dispose();
                }
            }

            AddGeneratedTexturesToTextureSet(ctx, generatedTextures, layerDocumentRect);
        }

        const long k_MaxTextureSetBytes = 2L << 30;

        static NativeArray<Color32> PadImageToSize(NativeArray<Color32> image, Vector2Int imageSize, Vector2Int paddedSize)
        {
            if (imageSize == paddedSize)
            {
                return image;
            }

            var padded = new NativeArray<Color32>(paddedSize.x * paddedSize.y, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            for (int row = 0; row < imageSize.y; row++)
            {
                NativeArray<Color32>.Copy(image, row * imageSize.x, padded, row * paddedSize.x, imageSize.x);
            }
            image.Dispose();
            return padded;
        }

        readonly struct GeneratedTexture
        {
            public readonly List<TextureSet.Layer> DestinationLayers;
            public readonly string Name;
            public readonly Texture2D Texture;
            public readonly Texture2D Thumbnail;

            public GeneratedTexture(List<TextureSet.Layer> destinationLayers, string name, Texture2D texture, Texture2D thumbnail)
            {
                DestinationLayers = destinationLayers;
                Name = name;
                Texture = texture;
                Thumbnail = thumbnail;
            }
        }

        static bool ValidateTextureSetSize(AssetImportContext ctx, List<GeneratedTexture> generatedTextures)
        {
            long textureSetBytes = 0;
            foreach (GeneratedTexture generatedTexture in generatedTextures)
            {
                Texture2D texture = generatedTexture.Texture;
                textureSetBytes += GraphicsFormatUtility.ComputeMipChainSize(texture.width, texture.height, texture.graphicsFormat, texture.mipmapCount);
            }

            if (textureSetBytes <= k_MaxTextureSetBytes)
            {
                return true;
            }

            GeneratedTexture lastTexture = generatedTextures[^1];
            ctx.LogImportError(
                $"Texture sets can contain at most [{k_MaxTextureSetBytes / (1024 * 1024)}] MB of texture data. " +
                $"The textures of texture set [{ctx.assetPath}] total [{textureSetBytes / (1024 * 1024)}] MB up to and including texture [{lastTexture.Name}]. " +
                $"Texture [{lastTexture.Name}] has size [{lastTexture.Texture.width}x{lastTexture.Texture.height}] and format [{lastTexture.Texture.graphicsFormat}]. " +
                "The importer added no textures.");
            return false;
        }

        static void DestroyGeneratedTextures(List<GeneratedTexture> generatedTextures)
        {
            foreach (GeneratedTexture generatedTexture in generatedTextures)
            {
                UnityEngine.Object.DestroyImmediate(generatedTexture.Texture);
                if (generatedTexture.Thumbnail != null)
                {
                    UnityEngine.Object.DestroyImmediate(generatedTexture.Thumbnail);
                }
            }
            generatedTextures.Clear();
        }

        static void AddGeneratedTexturesToTextureSet(AssetImportContext ctx, List<GeneratedTexture> generatedTextures, Rect documentRect)
        {
            foreach (GeneratedTexture generatedTexture in generatedTextures)
            {
                generatedTexture.Texture.name = generatedTexture.Name;
                generatedTexture.DestinationLayers.Add(new TextureSet.Layer()
                {
                    DocumentRect = documentRect,
                    Texture = generatedTexture.Texture,
                });
                ctx.AddObjectToAsset(generatedTexture.Name, generatedTexture.Texture, generatedTexture.Thumbnail);
            }
        }

        // Helper method to recursively find layers/groups with the "OUT_" or "MASK_" prefix
        private List<(string layerType, PSDExtractLayerData layerData)> FindExportableLayers(PSDExtractLayerData[] layers)
        {
            var exportableLayers = new List<(string,PSDExtractLayerData)>();
            if (layers == null)
                return exportableLayers;

            foreach (var layer in layers)
            {
                if (layer.bitmapLayer.Name.StartsWith("OUT_"))
                {
                    exportableLayers.Add(("OUT", layer));
                }
                else if (layer.bitmapLayer.Name.StartsWith("MASK_"))
                {
                    exportableLayers.Add(("MASK", layer));
                }
                else if (layer.children != null && layer.children.Length > 0)
                {
                    // If the parent is not an exportable group, check its children
                    exportableLayers.AddRange(FindExportableLayers(layer.children));
                }
            }
            return exportableLayers;
        }
    }
}
