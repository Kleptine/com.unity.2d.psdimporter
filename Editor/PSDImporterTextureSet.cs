using System;
using System.Collections.Generic;
using System.IO;
using PDNWrapper;
using UnityEngine;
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
                    AddTextureSetLayer(ctx, textureSet.Layers, layerDocumentRect, textureSet.name, flattenedTexture, flattenedThumbnail);
                }
                finally
                {
                    if (flattenedImage.IsCreated)
                        flattenedImage.Dispose();
                }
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
                        AddTextureSetLayer(ctx, destinationLayers, layerDocumentRect, textureName, texture, thumbnail);
                    }
                }
                finally
                {
                    if(imageData.IsCreated)
                        imageData.Dispose();
                }
            }
        }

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

        static void AddTextureSetLayer(AssetImportContext ctx, List<TextureSet.Layer> destinationLayers, Rect documentRect, string textureName,
            Texture2D texture, Texture2D thumbnail)
        {
            texture.name = textureName;
            destinationLayers.Add(new TextureSet.Layer()
            {
                DocumentRect = documentRect,
                Texture = texture,
            });
            ctx.AddObjectToAsset(textureName, texture, thumbnail);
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
