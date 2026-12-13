﻿
using BrickVault.Types;
using Diorama.Core;
using Diorama.Core.Filetypes.GSC;
using Diorama.Core.Filetypes.GSC.Components;
using Diorama.Core.Filetypes.GSC.Components.RESH;
using Diorama.Core.Filetypes.SHADERS;
using Diorama.Core.Filetypes.TEXTURES;
using Diorama.Core.IO;
using Diorama.Editor.Material;
using Diorama.Editor.Metadata;
using Diorama.Editor.ShaderSystem;
using Diorama.Rendering;
using OpenTK.Graphics.OpenGL4;
using OpenTK.Mathematics;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace Diorama.Editor
{
    public static class GSceneConverter
    {
        public static EditorScene FromGScene(GScene scene, NxgTextures nxg_textures, NxgTextures? cubemap_textures, out List<string> problems)
        {
            problems = new List<string>();

            EditorScene editorScene = new EditorScene();
            editorScene.OriginalScene = scene;
            editorScene.Name = Path.GetFileName(scene.Path);
            editorScene.SceneTransform = Matrix4.CreateScale(1f, 1f, -1f); // All meshes are flipped, so this unflips them

            editorScene.Metadata = GetMetadata(scene);

            Dictionary<ushort[], RenderIndicesBuffer> convertedIBuffer = new();
            Dictionary<VertexList, RenderVertexBuffer> convertedVBuffer = new();

            RenderMesh[] meshes = new RenderMesh[scene.MeshSceneBlock.Meshes.Length];
            for (int i = 0; i < scene.MeshSceneBlock.Meshes.Length; i++)
            {
                NuRenderMesh nuMesh = scene.MeshSceneBlock.Meshes[i];


                RenderVertexBuffer[] vBuffers = new RenderVertexBuffer[nuMesh.VertexBuffers.Length];
                for (int j = 0; j < vBuffers.Length; j++)
                {
                    var buffer = nuMesh.VertexBuffers[j];

                    if (!convertedVBuffer.ContainsKey(buffer))
                    {
                        var vBuffer = RenderVertexBuffer.FromBuffer(buffer);
                        convertedVBuffer.Add(buffer, vBuffer);
                        editorScene.Add(vBuffer);
                    }

                    vBuffers[j] = convertedVBuffer[buffer];
                }

                var indices = nuMesh.Indices;
                if (!convertedIBuffer.ContainsKey(indices))
                {
                    var ibu = RenderIndicesBuffer.FromBuffer(indices);
                    convertedIBuffer.Add(indices, ibu);
                    editorScene.GetOrAdd(ibu);
                }

                RenderIndicesBuffer iBuffer = convertedIBuffer[nuMesh.Indices];

                RenderMesh mesh = new RenderMesh(vBuffers, iBuffer);
                mesh.VerticesBase = (int)nuMesh.VerticesBase;
                mesh.VerticesCount = (int)nuMesh.VerticesCount;
                mesh.IndicesBase = (int)nuMesh.IndicesBase;
                mesh.IndicesCount = (int)nuMesh.IndicesCount;

                mesh.OriginalMesh = nuMesh;

                meshes[i] = mesh;
            }

            var textures = new List<RenderTexture>();
            var texStrings = scene.Metadata?.MetaStrings;

            try
            {
                if (nxg_textures?.TextureSet?.Textures != null)
                {
                    for (int i = 0; i < nxg_textures.TextureSet.Textures.Length; i++)
                    {
                        var texture = nxg_textures.TextureSet.Textures[i];
                        bool loadedExternal = texture.Data != null && texture.Data.Length > 0;

                        // LEGO City Undercover stores its texture pages as separate
                        // .TEX resources referenced by ResourceId. In this GHG, ResourceId
                        // is a 1-based index into ResourceHeader.References:
                        //   1 -> project_kestrel_tpage_dx11.tex (diffuse page)
                        //   2 -> project_kestrel_tpage_nrm_dx11.tex (normal page)
                        //
                        // Keep Header.Path empty for these entries. Their ResourceId is
                        // the original external-resource link; setting Path would make the
                        // version-1 texture writer treat the page as an embedded .nut image.
                        if (!loadedExternal &&
                            nxg_textures.TextureSet.Version == 1 &&
                            texture.Header != null &&
                            texture.Header.ResourceId > 0 &&
                            TryResolveTPageResourcePath(scene, texture.Header.ResourceId, out string tpagePath))
                        {
                            loadedExternal = TryLoadExternalTexture(texture, tpagePath, i, problems);
                            if (loadedExternal)
                            {
                                Console.WriteLine(
                                    $"Loaded LCU TPage slot {i} (resource id {texture.Header.ResourceId}): {tpagePath}");
                            }
                        }

                        // Ordinary LCU images (wheel, decal, normal, occlusion, etc.) are
                        // separate .nut resources named by the GHG metadata string table.
                        // Preserve the existing loading path for those entries and for
                        // other games that use this format.
                        if (!loadedExternal && texture.Data == null &&
                            nxg_textures.TextureSet.Version == 1 &&
                            texStrings != null && i < texStrings.Count)
                        {
                            string externalPath = texStrings[i]?.Value ?? string.Empty;
                            if (!string.IsNullOrWhiteSpace(externalPath) &&
                                !string.Equals(
                                    externalPath,
                                    NuTexGenHdr.DefaultName,
                                    StringComparison.OrdinalIgnoreCase))
                            {
                                texture.Header.Path = externalPath;
                                loadedExternal = TryLoadExternalTexture(texture, externalPath, i, problems);
                            }
                            else if (texture.Header.ResourceId <= 0)
                            {
                                problems.Add($"Texture slot {i} has no external resource path in the GHG metadata.");
                            }
                        }

                        // Build the OpenGL texture only after the external DDS payload has
                        // been loaded; otherwise FromNuTexture creates a white placeholder.
                        // The material's existing texture indices (e.g. TPage_LEGO_Hard
                        // diffuse=7 and normal=8) then resolve through the normal renderer.
                        RenderTexture renderTexture = RenderTexture.FromNuTexture(texture);

                        // In LCU's legacy TextureSet version 1, NuTexGenHdr.Name is not
                        // serialized. FromNuTexture therefore sees only the default
                        // "UnnamedImage" value. Preserve the GHG metadata string when it
                        // is valid, and fall back to the serialized legacy Path (or the
                        // resource-reference path for external TPage slots). Otherwise
                        // ConvertMetadata would rewrite every texture name as UnnamedImage.
                        if (nxg_textures.TextureSet.Version == 1)
                        {
                            renderTexture.GscName = ResolveLegacyTextureGscName(
                                scene,
                                texture,
                                texStrings,
                                i);
                        }

                        textures.Add(renderTexture);
                    }

                    editorScene.OriginalTextures = nxg_textures;
                }
            }
            catch (FileNotFoundException)
            {
                Console.WriteLine("No texture sheet found for scene, using blank textures");
            }

            var cubemap_tex = new List<RenderTexture>();

            try
            {
                //var nxg_textures = NxgTextures.Read(Path.ChangeExtension(filePath, "nxg_textures"));
                if (cubemap_textures != null)
                {
                    for (int i = 0; i < cubemap_textures.TextureSet.Textures.Length; i++)
                    {
                        cubemap_tex.Add(RenderTexture.FromNuTexture(cubemap_textures.TextureSet.Textures[i]));
                    }
                    editorScene.OriginalCubemapTextures = cubemap_textures;
                }
            }
            catch (FileNotFoundException)
            { // probably don't need this message, instead if a material requests an environment map then send an output message
                Console.WriteLine("No cubemap texture sheet found for scene, using blank textures (if appropriate)");
            }

            // TODO: Just do the reference sorting here instead
            EditorMaterial[] materials = new EditorMaterial[scene.MaterialBlock.Materials.Length];
            var embeddedTextures = scene.MaterialBlock.EmbeddedTextures;
            Dictionary<uint, NuMtlOldReferencedMaterial> toReplace = new();
            Dictionary<string, EditorScene> loaded = new();
            if (embeddedTextures != null)
            {
                for (int i = 0; i < embeddedTextures.Count; i++)
                {
                    var embed = embeddedTextures[i];
                    toReplace.Add(embed.ReplacedMaterialIndex, embed);

                    if (!loaded.ContainsKey(embed.SourceGsc))
                    {
                        string referencedPath = embed.SourceGsc.Replace("nxg", "dx11"); // dx11 files reference nxg replacement scenes

                        try
                        {
                            using RawFile gsceneFile = FileProvider.GetFile(referencedPath);
                            if (gsceneFile == null)
                            {
                                problems.Add($"Referenced material scene was not found: {referencedPath}. Its replacement material will be skipped.");
                                continue;
                            }

                            string texturesFilePath = Path.ChangeExtension(referencedPath, "nxg_textures");
                            GScene childScene = GScene.Parse(gsceneFile);

                            using RawFile texturesFile = FileProvider.GetFile(texturesFilePath);
                            NxgTextures childTextures = NxgTextures.Read(texturesFile);

                            string cubemapsFilePath = texturesFilePath.Replace(
                                "_dx11.nxg_textures",
                                "_cubemaps_dx11.nxg_textures",
                                StringComparison.OrdinalIgnoreCase);
                            using RawFile cubemapTexturesFile = FileProvider.GetFile(cubemapsFilePath);
                            NxgTextures childCubemaps = NxgTextures.Read(cubemapTexturesFile);

                            EditorScene loadedScene = GSceneConverter.FromGScene(childScene, childTextures, childCubemaps, out List<string> childProblems);
                            if (childProblems.Count == 0)
                            {
                                loaded.Add(embed.SourceGsc, loadedScene);
                            }
                            else
                            {
                                problems.AddRange(childProblems);
                            }
                        }
                        catch (Exception ex)
                        {
                            problems.Add($"Could not load referenced material scene '{referencedPath}': {ex.Message}");
                        }
                    }
                }
            }

            for (int i = 0; i < materials.Length; i++)
            {
                NuMaterialData nuMaterialData = scene.MaterialBlock.Materials[i];

                EditorMaterial material = new EditorMaterial(nuMaterialData, textures)
                {
                    OriginalIndex = i
                };

                if (toReplace.ContainsKey((uint)i))
                {
                    var materialReplacement = toReplace[(uint)i];

                    // Missing shared material scenes should not prevent the main GHG
                    // from opening. Keep the material embedded in this scene instead.
                    if (loaded.TryGetValue(materialReplacement.SourceGsc, out var childScene))
                    {
                        foreach (var mat in childScene.Materials)
                        {
                            if (mat.Name == materialReplacement.MaterialName)
                            {
                                material.OverridingReference = mat;
                                break;
                            }
                        }
                    }
                }

                materials[i] = material;

                editorScene.Materials.Add(material);
            }

            List<NuLightmapData> gsceneLightmaps = scene.LightmapDataBlock.Lightmaps;
            EditorLightmap[] lightmaps = new EditorLightmap[scene.LightmapDataBlock.Lightmaps.Count];
            for (int i = 0; i < lightmaps.Length; i++)
            {
                NuLightmapData nuLightmap = gsceneLightmaps[i];
                EditorLightmap lightmap = new EditorLightmap();
                lightmap.Original = nuLightmap;

                lightmap.AmbientOcclusion = ResolveTexture(textures, nuLightmap.AoTID);
                lightmap.Smooth = ResolveTexture(textures, nuLightmap.SmoothTID);
                lightmap.Directional0 = ResolveTexture(textures, nuLightmap.DirectionalTIDs0);
                lightmap.Directional1 = ResolveTexture(textures, nuLightmap.DirectionalTIDs1);
                lightmap.Directional2 = ResolveTexture(textures, nuLightmap.DirectionalTIDs2);
                lightmap.Offsets[0] = nuLightmap.TexCoordOffset0;
                lightmap.Offsets[1] = nuLightmap.TexCoordOffset1;
                lightmap.Scales[0] = nuLightmap.TexCoordScale0;
                lightmap.Scales[1] = nuLightmap.TexCoordScale1;

                lightmaps[i] = lightmap;
            }

            var display = scene.DisplayScene;
            int matrixId = -1;
            int materialId = -1;
            int lightmapId = -1;
            Dictionary<int, EditorGeometryObject> geometry = new();

            List<EditorClipObject> allClipObjects = new();

            if (display.DisplayItems != null)
            {
                for (int commandId = 0; commandId < display.DisplayItems.Count; commandId++)
                {
                    NuDefunctDisplayItem command = display.DisplayItems[commandId];
                    switch (command.Command)
                    {
                        case DisplayCommand.Material:
                            materialId = (int)command.Index;
                            break;
                        case DisplayCommand.LightMap:
                            lightmapId = (int)command.Index;
                            break;
                        case DisplayCommand.MaterialClip:
                            break;
                        case DisplayCommand.Matrix:
                            matrixId = (int)command.Index;
                            break;
                        case DisplayCommand.DynamicGeo:
                            break;
                        case DisplayCommand.Mesh:
                            NuTransformMtx local = display.TransformMtxs[matrixId];

                            Matrix4 mtx = local.AsMatrix();

                            RenderMesh mesh = meshes[command.Index];

                            EditorGeometryObject obj = new EditorGeometryObject();
                            obj.OriginalTransform = local;
                            obj.Mesh = mesh;
                            if (local.IsZero())
                            {
                                mtx = Matrix4.Identity;
                                obj.CanEditTransform = false;
                            }
                            obj.Transform = mtx;
                            if (materialId > -1)
                            {
                                obj.Material = materials[materialId];
                            }
                            if (lightmapId > 0)
                            {
                                obj.Lightmap = lightmaps[lightmapId];
                            }

                            if (scene.CharacterData.Count > 0)
                            {
                                obj.HighestDetail = scene.CharacterData[0];
                            }

                            //Meshes.Add(mesh);
                            geometry.Add(commandId, obj);
                            //editorScene.Objects.Add(obj);
                            break;
                    }
                }

                foreach (var displayClip in display.ClipObjects)
                {
                    EditorClipObject clip = new EditorClipObject();
                    clip.Original = displayClip;
                    foreach (var el in displayClip.Elements)
                    {
                        if (!geometry.ContainsKey(el.OldGeometryIndex)) continue;
                        var geo = geometry[el.OldGeometryIndex];
                        clip.Elements.Add(geo);
                        geo.Parent = clip; // TODO: Remove
                        geo.Material = materials[el.OldMaterialIndex];
                        geo.Original = el;
                    }

                    allClipObjects.Add(clip);
                    clip.SceneOwner = editorScene;
                }
            }
            else
            {
                foreach (var displayClip in display.ClipObjects)
                {
                    EditorClipObject clip = new EditorClipObject();
                    clip.Original = displayClip;
                    foreach (var el in displayClip.Elements)
                    {
                        NuTransformMtx local = display.TransformMtxs[el.TransformIndex];
                        Matrix4 mtx = local.AsMatrix();
                        RenderMesh mesh = meshes[el.MeshIndex];
                        EditorGeometryObject obj = new EditorGeometryObject();
                        obj.OriginalTransform = local;
                        obj.Transform = mtx;
                        if (local.IsZero())
                        {
                            mtx = Matrix4.Identity;
                            obj.CanEditTransform = false;
                        }
                        obj.Transform = mtx;
                        obj.Mesh = mesh;
                        if (el.MaterialIndex > -1)
                        {
                            obj.Material = materials[el.MaterialIndex];
                        }
                        if (el.LightmapIndex > -1 && lightmaps.Length > el.LightmapIndex)
                        {
                            obj.Lightmap = lightmaps[el.LightmapIndex];
                        }

                        if (scene.CharacterData.Count > 0)
                        {
                            obj.HighestDetail = scene.CharacterData[0];
                        }

                        clip.Elements.Add(obj);
                        obj.Parent = clip;
                        obj.Original = el;
                        //geometry.Add(i, obj);
                    }
                    allClipObjects.Add(clip);
                    clip.SceneOwner = editorScene;
                }
            }


            for (int i = 0; i < display.SceneInstances.Count; i++)
            {
                var instance = display.SceneInstances[i];
                EditorSceneObject sceneObject = new EditorSceneObject();
                editorScene.Objects.Add(sceneObject);
                sceneObject.Name = $"SceneInstance_{i}";
                sceneObject.FadeDistances = instance.FadeDistances; // TODO: probably dangerous?
                sceneObject.ApproxSize = instance.ApproxSize;

                var geoBounds = display.BoundsCenterAndDistSqrd[i];
                sceneObject.BoundsCenterAndDistSqrd = new Vector4(geoBounds.X, geoBounds.Y, geoBounds.Z, geoBounds.W);

                var extents = display.BoundsExtentsAndRadius[i];
                sceneObject.BoundsExtentsAndRadius = new Vector4(extents.X, extents.Y, extents.Z, extents.W);

                if (instance.ClipObjectIndex > -1)
                {
                    sceneObject.ClipObject = allClipObjects[instance.ClipObjectIndex];
                    sceneObject.ClipObject.Parent = sceneObject;
                }

                if (instance.HasLods)
                {
                    sceneObject.Lods = new EditorLodGroup[4];

                    for (int j = 0; j < instance.Lods.Length; j++)
                    {
                        var lod = instance.Lods[j];
                        sceneObject.Lods[j] = new(j);
                        sceneObject.Lods[j].FadeDistance = instance.FadeDistances[j];

                        if (lod.NumInstances == 0) continue;

                        sceneObject.Lods[j].Spare = new();
                        for (int k = 0; k < lod.NumInstances; k++)
                        {
                            if (lod.LodHeirarchical == 0)
                            {
                                var lodClip = allClipObjects[lod.FirstInstance + k];
                                sceneObject.Lods[j].ClipObject = lodClip;
                                lodClip.Parent = sceneObject;
                                sceneObject.Lods[j].Spare.Add(lodClip);
                            }
                            else
                            {
                                var childInstance = display.SceneInstances[lod.FirstInstance + k];
                                var lodClip = allClipObjects[childInstance.ClipObjectIndex];
                                sceneObject.Lods[j].ClipObject = lodClip;
                                lodClip.Parent = sceneObject;
                                sceneObject.Lods[j].Spare.Add(lodClip);
                            }
                        }
                    }

                    sceneObject.UseLodGroups = true;
                }
            }

            for (int i = 0; i < display.SpecialObjects.Count; i++)
            {
                var specialObject = display.SpecialObjects[i];
                if (specialObject.Name == null)
                {
                    specialObject.Name = scene.NameTable.Names.GetString((int)specialObject.NameIndex);
                }
                EditorSpecialObject eSpecialObject = new EditorSpecialObject(specialObject);
                editorScene.SpecialObjects.Add(eSpecialObject);
                if (specialObject.InstanceIndex != -1)
                {
                    EditorSceneObject sceneObject = (EditorSceneObject)editorScene.Objects[specialObject.InstanceIndex];
                    sceneObject.SpecialObject = eSpecialObject;
                }
            }

            editorScene.Textures = new ObservableCollection<RenderTexture>(textures);
            editorScene.CubemapTextures = new ObservableCollection<RenderTexture>(cubemap_tex);

            if (scene.CharacterData.Count > 0)
            {
                var char0data = scene.CharacterData[0];

                var joints = char0data.JointData;
                var jointTransforms = char0data.Inv_Wt;

                for (int i = 0; i < joints.Count; i++)
                {
                    var mtx = jointTransforms[i].mtx.ToMatrix4().Inverted();
                    var joint = new EditorJoint(joints[i], mtx, editorScene);

                    if (joint.Original.ParentIndex != 255)
                    {
                        EditorJoint parent = (EditorJoint)editorScene.AllJoints[joint.Original.ParentIndex];
                        joint.Parent = parent;
                    }
                    else
                    {
                        editorScene.Joints.Add(joint);
                    }

                    editorScene.AllJoints.Add(joint);
                }

                var poiData = char0data.PointsOfInterest;
                for (int i = 0; i < poiData.Count; i++)
                {
                    var poi = poiData[i];
                    editorScene.PoIs.Add(new EditorPointOfInterest(poi, editorScene)
                    {
                        Parent = (EditorJoint)editorScene.AllJoints[poi.ParentJointIdx]
                    });
                }

                EditorLayerMetadata[] metadataItems = new EditorLayerMetadata[char0data.LayerMetadata.Count];
                for (int i = 0; i < char0data.LayerMetadata.Count; i++)
                {
                    var metadata = char0data.LayerMetadata[i];

                    var editorMetadata = new EditorLayerMetadata(metadata)
                    {
                        SceneOwner = editorScene
                    };

                    if (metadata.JointIndex != 255)
                    {
                        editorMetadata.Joint = (EditorJoint)editorScene.AllJoints[metadata.JointIndex];
                    }
                    if (metadata.SpecialIndex != -1)
                    {
                        editorMetadata.SpecialObject = (EditorSpecialObject)editorScene.SpecialObjects[metadata.SpecialIndex];
                    }

                    metadataItems[i] = editorMetadata;
                }

                for (int i = 0; i < char0data.Layers.Count; i++)
                {
                    var layer = char0data.Layers[i];

                    var editorLayer = new EditorLayer(layer);

                    int total = layer.NumRigids + layer.NumSkins;
                    for (int j = 0; j < total; j++)
                    {
                        editorLayer.LayerItems.Add(metadataItems[layer.MetaDataIndex + j]);
                    }

                    editorScene.Layers.Add(editorLayer);
                }

                for (int i = 0; i < scene.CharacterData.Count; i++)
                {
                    var lodGroup = scene.CharacterData[i];
                    for (int j = 0; j < lodGroup.LayerMetadata.Count; j++)
                    {
                        var metadata = lodGroup.LayerMetadata[j];

                        if (metadata.SpecialIndex != -1)
                        {
                            EditorSpecialObject obj = (EditorSpecialObject)editorScene.SpecialObjects[metadata.SpecialIndex];
                            obj.LODGroup = i;
                        }
                    }
                }
            }

            if (scene.Metadata != null) // A bit of a sanity check
            {
                if (scene.Metadata.MetaStrings.Count != textures.Count)
                {
                    problems.Add("Caution: Number of textures referenced in scene does not match number of textures in nxg_textures file - This will likely crash in-game!");
                    problems.Add("    Ensure you save both the scene and the textures file so they stay synchronised!");
                }
                else
                {
                    var metaStrings = scene.Metadata.MetaStrings;
                    for (int i = 0; i < metaStrings.Count; i++)
                    {
                        textures[i].GscName = metaStrings[i].Value;
                    }
                }
            }

            return editorScene;
        }

        public static EditorScene FromGScene(string filePath, out List<string> problems)
        {
            GScene scene = GScene.Parse(filePath);

            NxgTextures textures = null;
            try
            {
                textures = NxgTextures.Read(Path.ChangeExtension(filePath, "nxg_textures"));
            }
            catch (Exception ex)
            {
                Console.WriteLine("Could not open / parse nxg_textures file!");
            }

            NxgTextures cubemap_textures = null;
            string? directory = Path.GetDirectoryName(filePath);
            string fileName = Path.GetFileNameWithoutExtension(filePath);

            string cubemapPath = Path.Combine(
                directory ?? "",
                $"{fileName}_cubemaps_dx11.nxg_textures"
            );

            try
            {
                cubemap_textures = NxgTextures.Read(cubemapPath);
            }
            catch (Exception ex)
            {
                Console.WriteLine("Could not open / parse cubemap.nxg_textures file!");
            }

            EditorScene editorScene = FromGScene(scene, textures, cubemap_textures, out problems);

            return editorScene;
        }

        private static bool ConvertToBool(byte val)
        {
            if (val == 1)
                return true;
            if (val == 0)
                return false;
            throw new Exception("Invalid variable contents!");
        }

        private static string ResolveLegacyTextureGscName(
            GScene scene,
            NuTexture texture,
            List<NuDynamicString>? texStrings,
            int textureIndex)
        {
            string metadataName = texStrings != null && textureIndex < texStrings.Count
                ? texStrings[textureIndex]?.Value ?? string.Empty
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(metadataName) &&
                !string.Equals(
                    metadataName,
                    NuTexGenHdr.DefaultName,
                    StringComparison.OrdinalIgnoreCase))
            {
                return metadataName;
            }

            if (!string.IsNullOrWhiteSpace(texture.Header?.Path))
                return texture.Header.Path;

            // TPage slots intentionally have an empty Header.Path and use a
            // 1-based ResourceId into the GHG resource-reference table. Keep a
            // stable metadata name for those entries if an older Diorama save
            // has already replaced their original MetaString with UnnamedImage.
            if (texture.Header != null &&
                texture.Header.ResourceId > 0 &&
                TryResolveTPageResourcePath(scene, texture.Header.ResourceId, out string tpagePath))
            {
                string tpageName = Path.GetFileNameWithoutExtension(tpagePath)
                    .Replace("_dx11", string.Empty, StringComparison.OrdinalIgnoreCase);
                return $"Project_Kestrel/Kestrel_Data/LEGOTpage/{tpageName}.nut";
            }

            // An empty value is intentional for an unassigned texture slot. The
            // texture editor will assign a unique .nut Path/GscName when a DDS is
            // imported; do not write the default "UnnamedImage" placeholder.
            return string.Empty;
        }

        private static bool TryResolveTPageResourcePath(
            GScene scene,
            short resourceId,
            out string resourcePath)
        {
            resourcePath = string.Empty;

            if (resourceId <= 0 ||
                scene?.ResourceHeader?.References == null ||
                scene.ResourceHeader.FileTree == null)
            {
                return false;
            }

            // The LCU NXG texture header stores these resource identifiers as
            // 1-based indices into the GHG resource-reference vector.
            int referenceIndex = resourceId - 1;
            if (referenceIndex < 0 ||
                referenceIndex >= scene.ResourceHeader.References.Count)
            {
                return false;
            }

            var reference = scene.ResourceHeader.References[referenceIndex];

            // TPage dependencies are resource type 5 (.tex). Do not reinterpret
            // unrelated non-zero ResourceIds used by other formats.
            if (reference.Type != 5)
                return false;

            Dictionary<int, string> indexedFiles = scene.ResourceHeader.FileTree.GetIndexedFiles();
            if (!indexedFiles.TryGetValue(unchecked((int)reference.Hash), out resourcePath))
                return false;

            if (!Path.GetExtension(resourcePath).Equals(".tex", StringComparison.OrdinalIgnoreCase))
            {
                resourcePath = string.Empty;
                return false;
            }

            return true;
        }

        private static bool TryLoadExternalTexture(
            NuTexture texture,
            string resourcePath,
            int textureIndex,
            List<string> problems)
        {
            // A loose GHG can be opened without configuring a game archive/extracted-file
            // provider. In that case external LCU .tex resources cannot be resolved, but
            // the scene itself should still open with placeholder textures.
            if (!FileProvider.IsInitialized)
            {
                problems.Add(
                    $"Texture slot {textureIndex}: skipped external resource '{resourcePath}' because no game File Provider is configured. " +
                    "Configure the game archive or extracted-resource location in Settings to load external textures.");
                return false;
            }

            try
            {
                using RawFile externalFile = FileProvider.GetFile(resourcePath);
                if (externalFile == null)
                {
                    problems.Add($"Texture slot {textureIndex}: external resource was not found: {resourcePath}");
                    return false;
                }

                if (externalFile.fileStream.Length < 4)
                {
                    problems.Add($"Texture slot {textureIndex}: external resource is too small to be a DDS file: {resourcePath}");
                    return false;
                }

                string signature = externalFile.ReadString(4);
                externalFile.Seek(0, SeekOrigin.Begin);
                if (signature != "DDS ")
                {
                    problems.Add($"Texture slot {textureIndex}: resource '{resourcePath}' does not have a DDS header (found '{signature}').");
                    return false;
                }

                texture.Calculate(externalFile);
                if (texture.Data == null || texture.Data.Length == 0)
                {
                    problems.Add($"Texture slot {textureIndex}: DDS resource contained no image data: {resourcePath}");
                    return false;
                }

                Console.WriteLine($"Loaded external LCU texture [{textureIndex}]: {resourcePath}");
                return true;
            }
            catch (Exception ex)
            {
                problems.Add($"Texture slot {textureIndex}: failed to load '{resourcePath}': {ex.Message}");
                return false;
            }
        }

        static RenderTexture ResolveTexture(List<RenderTexture> textures, int index)
        {
            if (index < 0 || textures.Count <= (index))
                return RenderTexture.GetWhiteTexture();

            return textures[index];
        }

        static EditorMetadata GetMetadata(GScene scene)
        {
            Dictionary<int, string> files = scene.ResourceHeader.FileTree.GetIndexedFiles();

            EditorMetadata metadata = new EditorMetadata();
            foreach (var reference in scene.ResourceHeader.References)
            {
                EditorResourceReference editorRef = new EditorResourceReference();

                if (!files.TryGetValue((int)reference.Hash, out string path))
                {
                    throw new Exception("File not found in resource header!");
                }

                editorRef.FilePath = path;
                editorRef.Type = reference.Type;
                editorRef.PlatformsAndClasses = reference.PlatformsAndClasses;

                if (reference.Checksum != null)
                {
                    editorRef.Checksum = reference.Checksum.Checksum;
                }

                metadata.Resources.Add(editorRef);
            }

            return metadata;
        }

        public static void Write(EditorScene scene)
        {
            var nuScene = scene.OriginalScene;
            ConvertResourceHeader(scene);
            ConvertMaterials(scene);
            ConvertMetadata(scene);
            ConvertCharacterData(scene);

            HandleShaders(scene);

            CreateNameTable(scene);

            string path = nuScene.Path;

#if DEBUG
            //path = path.Replace(".GSC", "_1.GSC").Replace(".GHG", "_1.GHG");
#endif

            using (RawFile file = RawFile.Create(path))
            {
                GSerializationContext ctx = new GSerializationContext();
                nuScene.Write(file, ctx);
            }
        }

        private const string defaultString = "default_string";
        public static void CreateNameTable(EditorScene scene)
        {
            // Some GHG versions (including the LEGO City Undercover files) store
            // character-layer names as offsets into the original LBTN name buffer.
            // Rebuilding the table from only SpecialObjects invalidates those offsets
            // and can make a saved scene crash when it is opened again.
            NuAlignedBuffer nameTable = scene.OriginalScene.NameTable.Names;
            if (nameTable == null)
            {
                nameTable = new NuAlignedBuffer();
                nameTable.SetPadding(1);
                nameTable.AddString(defaultString);
                nameTable.Finalise();
                scene.OriginalScene.NameTable.Names = nameTable;
            }

            List<byte> buffer = new List<byte>(nameTable.Buffer ?? Array.Empty<byte>());

            foreach (EditorSpecialObject specialObject in scene.SpecialObjects)
            {
                string objectName = specialObject.Name ?? string.Empty;
                uint oldIndex = specialObject.Original.NameIndex;

                // Keep the original index whenever the name has not changed.
                if (oldIndex < buffer.Count && ReadName(buffer, (int)oldIndex) == objectName)
                    continue;

                // Reuse an existing entry when this name is already in the table.
                int existingIndex = FindNameIndex(buffer, objectName);
                if (existingIndex >= 0)
                {
                    specialObject.Original.NameIndex = (uint)existingIndex;
                    continue;
                }

                // Append instead of rebuilding: all pre-existing offsets stay valid.
                if (buffer.Count > 0 && buffer[buffer.Count - 1] != 0)
                    buffer.Add(0);

                specialObject.Original.NameIndex = (uint)buffer.Count;
                buffer.AddRange(Encoding.UTF8.GetBytes(objectName));
                buffer.Add(0);
            }

            nameTable.Buffer = buffer.ToArray();
        }

        private static string ReadName(List<byte> buffer, int offset)
        {
            int end = offset;
            while (end < buffer.Count && buffer[end] != 0)
                end++;

            return Encoding.UTF8.GetString(buffer.Skip(offset).Take(end - offset).ToArray());
        }

        private static int FindNameIndex(List<byte> buffer, string value)
        {
            int start = 0;
            while (start < buffer.Count)
            {
                int end = buffer.IndexOf(0, start);
                if (end < 0)
                    end = buffer.Count;

                string candidate = Encoding.UTF8.GetString(buffer.Skip(start).Take(end - start).ToArray());
                if (candidate == value)
                    return start;

                start = end + 1;
            }

            return -1;
        }

        public static void ConvertCharacterData(EditorScene scene)
        {
            var char0data = scene.OriginalScene.CharacterData;

            //if (char0data != null && char0data.Count > 1)
            //{
            //    var item0 = char0data[0];
            //    char0data.Clear();
            //    char0data.Add(item0);
            //}
        }

        public static void ConvertMaterials(EditorScene scene)
        {
            foreach (var mat in scene.Materials)
            {
                mat.Original.Diffuse0Index = scene.Textures.IndexOf(mat.Diffuse0);
                mat.Original.Diffuse1Index = scene.Textures.IndexOf(mat.Diffuse1);
                mat.Original.Normal0Index = scene.Textures.IndexOf(mat.Normal0);
                mat.Original.Normal1Index = scene.Textures.IndexOf(mat.Normal1);

                mat.Original.Specular0Index = scene.Textures.IndexOf(mat.Specular0);

                mat.Original.OldTid = mat.Original.Diffuse0Index;

                //mat.Original.materialFlags_glow = 1;
                //mat.Original.KGlow = 0.8f;
            }
        }

        public static void ConvertResourceHeader(EditorScene scene)
        {
            var nuScene = scene.OriginalScene;
            var rawResources = scene.Metadata.Resources;

            List<EditorResourceReference> resources = scene.Metadata.Resources.OrderBy(x => x.Type).ToList();

            int referenceCount = scene.Metadata.Resources.Count;

            List<NuResourceReference> references = new List<NuResourceReference>();

            string[] paths = new string[referenceCount];

            for (int i = 0; i < referenceCount; i++)
            {
                paths[referenceCount - 1 - i] = resources[i].FilePath = NuExtensions.StandardiseLower(resources[i].FilePath);
            }

            NuFileTree filetree = NuFileTree.FromPaths(paths, scene.OriginalScene.ResourceHeader.FileTree.Version);

            Dictionary<int, string> fileDictionary = filetree.GetIndexedFiles();

            foreach (var reference in resources)
            {
                int hash = -1;
                foreach (int key in fileDictionary.Keys)
                {
                    if (fileDictionary[key] == reference.FilePath)
                    {
                        hash = key;
                        break;
                    }
                }

                //if (hash == -1) throw new Exception("Error when serializing resources!");

                NuResourceReference nuReference = new NuResourceReference()
                {
                    Type = reference.Type,
                    Hash = (uint)hash,
                    PlatformsAndClasses = reference.PlatformsAndClasses,
                    Discipline = -1
                };

                if (reference.Checksum != null)
                {
                    nuReference.Checksum = new NuCheckSum()
                    {
                        Checksum = reference.Checksum
                    };
                }

                references.Add(nuReference);
            }

            nuScene.ResourceHeader.References = references;
            nuScene.ResourceHeader.FileTree = filetree;
        }

        public static void ConvertMetadata(EditorScene scene)
        {
            GScene_4F originalScene = (GScene_4F)scene.OriginalScene;

            List<NuDynamicString> textureStrings = new List<NuDynamicString>();
            foreach (var tex in scene.Textures)
            {
                textureStrings.Add(new NuDynamicString(tex.GscName));
            }

            originalScene.Metadata.MetaStrings = textureStrings;

            // A GHG stores texture information in two separate tables:
            //   - ATEM / Metadata.MetaStrings
            //   - HGXT / TextureHeaders.Headers
            // Keep both tables in the same slot order as the NXG_TEXTURES
            // TextureSet.TextureHeaders vector. Updating ATEM alone leaves HGXT
            // stale when a texture is added or removed; LCU can then hang while
            // resolving the texture slots during loading.
            SynchronizeTextureHeaderTable(originalScene, scene);
        }

        private static void SynchronizeTextureHeaderTable(GScene_4F originalScene, EditorScene scene)
        {
            NuTextureHeaders textureTable = originalScene.TextureHeaders;
            if (textureTable == null)
            {
                if (scene.Textures.Count != 0)
                {
                    throw new InvalidOperationException(
                        "Cannot synchronize texture slots because this GHG has no HGXT texture-header table.");
                }

                return;
            }

            List<NuTextureHeader> rebuiltHeaders = new List<NuTextureHeader>(scene.Textures.Count);

            for (int i = 0; i < scene.Textures.Count; i++)
            {
                NuTexture source = scene.Textures[i]?.Original;
                NuTexGenHdr sourceHeader = source?.Header;
                if (sourceHeader == null)
                {
                    throw new InvalidOperationException(
                        $"Texture slot {i} has no source texture header; refusing to write mismatched HGXT metadata.");
                }

                if (sourceHeader.Checksum == null || sourceHeader.Checksum.Length != 16)
                {
                    throw new InvalidOperationException(
                        $"Texture slot {i} has an invalid 16-byte texture checksum.");
                }

                NuTextureHeader targetHeader = new NuTextureHeader
                {
                    Hash = sourceHeader.Checksum.ToArray(),
                    ResourceId = sourceHeader.ResourceId,
                    Type = sourceHeader.NutType
                };

                if (textureTable.Version < 0x0C)
                {
                    // In legacy HGXT versions an empty path is encoded as a zero-length
                    // aligned buffer (null), not as a one-byte NUL string. This is how
                    // the original LCU TPage slots are represented.
                    targetHeader.Path = string.IsNullOrEmpty(sourceHeader.Path)
                        ? null!
                        : sourceHeader.Path;
                    targetHeader.Flags = sourceHeader.Flags;
                }
                else
                {
                    targetHeader.Path = sourceHeader.Path ?? string.Empty;
                    targetHeader.Name = sourceHeader.Name ?? string.Empty;

                    if (textureTable.Version > 0x0C)
                    {
                        targetHeader.Level = sourceHeader.Level;
                        targetHeader.ObjectId = sourceHeader.ObjectId ?? string.Empty;
                        targetHeader.FixupTypeAsU8 = sourceHeader.FixupType;
                    }
                }

                rebuiltHeaders.Add(targetHeader);
            }

            textureTable.Headers = rebuiltHeaders;

            if (textureTable.Headers.Count != originalScene.Metadata.MetaStrings.Count)
            {
                throw new InvalidOperationException(
                    $"Texture table mismatch: HGXT has {textureTable.Headers.Count} entries, " +
                    $"but ATEM has {originalScene.Metadata.MetaStrings.Count} entries.");
            }
        }

        public static void HandleShaders(EditorScene scene)
        {
            bool needed = false;
            foreach (var eMat in scene.Materials)
            {
                if (eMat.FingerprintChanged)
                {
                    needed = true;
                    break;
                }
            }

            if (!needed) return;

            string savePath = Path.GetDirectoryName(scene.OriginalScene.Path);

            List<string> shaderPaths = new();

            string[] shadersExtensions = ["pc_shaders", "ps4_shaders"];
            bool foundAnyShaders = false;

            foreach (var ext in shadersExtensions)
            {
                string shadersFilePath = Path.ChangeExtension(scene.OriginalScene.Path, ext);
                if (Path.Exists(shadersFilePath))
                {
                    foundAnyShaders = true;
                    shaderPaths.Add(shadersFilePath);
                    Console.WriteLine($"Found shaders file: {Path.GetFileName(shadersFilePath)}");
                }
            }
            //bool foundAnyShaders = false;
            //foreach (var file in scene.Metadata.Resources)
            //{
            //    string clean = file.FilePath.ToLower();
            //    string diskFilepath = Path.Combine(savePath, Path.GetFileName(clean));
            //    if (clean.Contains("shaders") && Path.Exists(diskFilepath))
            //    {
            //        foundAnyShaders = true;

            //        shaderPaths.Add(diskFilepath);
            //        Console.WriteLine($"Found shaders file: {Path.GetFileName(clean)}");
            //    }
            //}

            //if (foundAnyShaders == false)
            //{
            //    Console.WriteLine("Could not find any shaders files that are referenced in the resource header - Cannot update shaders!");
            //}

            foreach (var shaderPath in shaderPaths)
            {
                string shaderExtension = Path.GetExtension(shaderPath);

                NxgShaders shaders = null;

                using (RawFile file = new RawFile(shaderPath))
                {
                    shaders = NxgShaders.Read(file);

                    HashSet<uint> fileShaderHashes = shaders.ShaderCache.Select(s => s.ConfigHash).ToHashSet();

                    int set = -1;

                    for (int i = 0; i < EditorMaterial.MaxShaderSet; i++)
                    {
                        bool validSet = true;
                        foreach (var eMat in scene.Materials)
                        {
                            bool emptySet = true;
                            var nuMat = eMat.Original;
                            foreach (uint shaderHash in eMat.EnumerateShadersInSet(i))
                            {
                                emptySet = false;
                                if (!fileShaderHashes.Contains(shaderHash))
                                {
                                    validSet = false;
                                    break;
                                }
                                else
                                {
                                    Console.WriteLine($"Valid shader on {i}");
                                }
                            }

                            if (emptySet)
                                validSet = false;

                            if (!validSet)
                                break;
                        }

                        if (validSet)
                        {
                            set = i;
                            break;
                        }

                    }

                    if (set == -1)
                    {
                        Console.WriteLine($"Could not determine correct shader set in file: {shaderPath}");
                        Console.WriteLine("This file will be skipped and will de-synchronise");
                        continue;
                    }

                    List<NxgShader> neededShaders = new();

                    HashSet<uint> neededShaderHashes = new();

                    var setArray = EditorShaderSystem.GetShaderSet();

                    Dictionary<string, HashSet<uint>> shadersToLocate = new();

                    HashSet<NuMaterialData> handledMaterials = new();

                    foreach (var eMat in scene.Materials)
                    {
                        if (!handledMaterials.Add(eMat.Original)) continue;

                        if (eMat.FingerprintChanged)
                        {
                            var fingerprint = eMat.Fingerprint;

                            var fileIndex = fingerprint.Fingerprint.FileIndex;

                            var substitute = EditorShaderSystem.GetSet(setArray, fileIndex, fingerprint.Fingerprint.MaterialName);

                            for (int i = 0; i < EditorMaterial.MaxShaderSet; i++)
                            {
                                uint[] hashArray = eMat.GetShaderSet(i);
                                if (hashArray == null)
                                    break;

                                Array.Copy(substitute.GetSet(i), 0, hashArray, 0, hashArray.Length);
                            }

                            string path = EditorShaderSystem.IndexedFiles[fileIndex];

                            path = Path.ChangeExtension(path, shaderExtension);

                            if (!shadersToLocate.ContainsKey(path))
                                shadersToLocate.Add(path, new HashSet<uint>());

                            foreach (uint hash in eMat.EnumerateShadersInSet(set))
                            {
                                shadersToLocate[path].Add(hash);
                            }
                        }
                        else
                        {
                            foreach (uint shaderHash in eMat.EnumerateShadersInSet(set))
                            {
                                if (neededShaderHashes.Contains(shaderHash)) continue;

                                neededShaders.Add(shaders.GetShader(shaderHash));
                                neededShaderHashes.Add(shaderHash);
                            }
                        }
                    }

                    foreach ((string otherFilePath, HashSet<uint> otherShaders) in shadersToLocate)
                    {
                        RawFile newShadersFile = null;
                        if (FileProvider.State == FileProvider.FileProviderState.Archives)
                        {
                            string datName = GetDatFile(otherFilePath);
                            string filePath = otherFilePath.Substring(datName.Length + 1);
                            newShadersFile = FileProvider.GetFileFromArchive(datName, filePath);
                        }
                        else
                        {
                            newShadersFile = FileProvider.GetFile(otherFilePath);
                        }

                        using (newShadersFile)
                        {
                            NxgShaders newShaders = NxgShaders.Read(newShadersFile);

                            foreach (var shader in newShaders.ShaderCache)
                            {
                                if (otherShaders.Contains(shader.ConfigHash) && neededShaderHashes.Add(shader.ConfigHash))
                                {
                                    neededShaders.Add(shader);
                                }
                            }
                        }
                    }

                    shaders.ShaderCache = neededShaders;
                }

                using (RawFile file = RawFile.Create(shaderPath))
                {
                    shaders.Handle(new SchemaSerializer(file, true), 0);
                }
            }
        }

        public static string GetDatFile(string path)
        {
            string dat = "";

            for (int i = 0; i < path.Length; i++)
            {
                if (path[i] == '\\') break;

                dat = dat + path[i];
            }

            return dat;
        }
    }
}
