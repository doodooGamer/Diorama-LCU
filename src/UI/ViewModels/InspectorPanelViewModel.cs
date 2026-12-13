using Avalonia.Threading;
using Diorama.Core;
using Diorama.Core.Filetypes.GSC.Components;
using Diorama.Editor;
using Diorama.Editor.Material;
using Diorama.Editor.glTF;
using Diorama.Rendering;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;

namespace Diorama.UI.ViewModels
{
    public class InspectorPanelViewModel : INotifyPropertyChanged
    {
        public SceneController Controller { get; }

        public event PropertyChangedEventHandler? PropertyChanged;

        public InspectorPanelViewModel(SceneController controller)
        {
            Controller = controller;
        }

        public void ReplaceMesh(string path)
        {
            if (string.IsNullOrEmpty(path) || Controller.SelectedGeometry == null) return;

            var selectedGeo = Controller.SelectedGeometry;
            var scene = selectedGeo.Parent.SceneOwner;

            RenderService.Current.Enqueue(() =>
            {
                try
                {
                    RenderMesh newMesh = IsGLTF(path)
                        ? glTFConverter.GetObjectsFromGltf(path, selectedGeo.Mesh, scene)
                        : OBJConverter.MeshFromOBJ(path, selectedGeo.Mesh, scene);
                    selectedGeo.Mesh = newMesh;
                }
                catch (Exception ex)
                {
                    Controller.ShowMessageDialog("Could not import from file", [ex.Message]);
                }
            });
        }

        /// <summary>
        /// Imports an OBJ/glTF as a new geometry part alongside the selected part.
        /// This currently targets the legacy display-list layout used by LCU (PSID 0x17).
        /// The imported part receives an independent clone of the selected part's material,
        /// and inherits its lightmap and transform.
        /// </summary>
        public void AddMesh(string path)
        {
            var selectedGeo = Controller.SelectedGeometry;
            if (string.IsNullOrWhiteSpace(path) || selectedGeo == null) return;

            var clip = selectedGeo.Parent;
            var editorScene = clip?.SceneOwner;
            var originalScene = editorScene?.OriginalScene;
            var display = originalScene?.DisplayScene;

            if (clip?.Original == null || editorScene == null || originalScene == null || display == null)
            {
                Controller.ShowMessageDialog("Cannot add mesh part", ["The selected geometry is not connected to a serializable clip object."]);
                return;
            }

            if (display.DisplayItems == null || display.Version >= 0x22)
            {
                Controller.ShowMessageDialog("Mesh insertion is not supported for this scene layout", [
                    "This implementation supports the legacy display-list layout used by the supplied LEGO City Undercover vehicle (PSID version 0x17)."
                ]);
                return;
            }

            if (selectedGeo.Mesh?.OriginalMesh == null || selectedGeo.Material?.Original == null)
            {
                Controller.ShowMessageDialog("Cannot add mesh part", ["Select a geometry part with a valid mesh and material first."]);
                return;
            }

            var materialBlock = originalScene.MaterialBlock;
            if (materialBlock?.Materials == null)
            {
                Controller.ShowMessageDialog("Cannot add mesh part", ["The scene does not contain a writable material block."]);
                return;
            }

            // Independent material copies are currently validated for the legacy LCU
            // material layout. Later material versions use nested/reference semantics.
            if (materialBlock.Version > 0xF8)
            {
                Controller.ShowMessageDialog("Cannot add independent material", [
                    $"Material block version 0x{materialBlock.Version:X} uses nested material references that this experimental clone path does not yet support."
                ]);
                return;
            }

            RenderService.Current.Enqueue(() =>
            {
                try
                {
                    // The importers write into OriginalMesh. Give them a separate mesh
                    // record so the selected/original part is not modified.
                    NuRenderMesh newNuMesh = CreateStaticMeshTemplate(selectedGeo.Mesh.OriginalMesh);

                    var templateIndices = RenderIndicesBuffer.FromBuffer(selectedGeo.Mesh.OriginalMesh.Indices);
                    templateIndices.Finalise();
                    var template = new RenderMesh(selectedGeo.Mesh.VertexBuffers, templateIndices)
                    {
                        OriginalMesh = newNuMesh,
                        VerticesBase = selectedGeo.Mesh.VerticesBase,
                        VerticesCount = selectedGeo.Mesh.VerticesCount,
                        IndicesBase = selectedGeo.Mesh.IndicesBase,
                        IndicesCount = selectedGeo.Mesh.IndicesCount
                    };

                    RenderMesh importedMesh = IsGLTF(path)
                        ? glTFConverter.GetObjectsFromGltf(path, template, editorScene)
                        : OBJConverter.MeshFromOBJ(path, template, editorScene);

                    if (importedMesh?.OriginalMesh == null)
                        throw new InvalidOperationException("The importer did not produce a valid mesh.");

                    // Create a fully independent material by round-tripping the selected
                    // material through Diorama's own version-aware GHG schema serializer.
                    // This avoids copying private/runtime fields by reflection.
                    if (materialBlock.Materials.Length != editorScene.Materials.Count)
                        throw new InvalidOperationException("The editor material list and serialized material block are out of sync.");

                    int materialIndex = materialBlock.Materials.Length;
                    if (materialIndex > short.MaxValue)
                        throw new InvalidOperationException("The scene has reached the maximum material index supported by this clip format.");

                    EditorMaterial clonedMaterial = CloneEditorMaterial(
                        selectedGeo.Material,
                        editorScene,
                        materialBlock,
                        materialIndex);

                    // Preserve the Add Part vertex-colour behavior on the new independent
                    // material, without changing the material assigned to the source part.
                    if (MeshHasColorSet0(importedMesh))
                        clonedMaterial.Colour = true;

                    // Add the imported mesh to HSEM without renumbering existing meshes.
                    var meshBlock = originalScene.MeshSceneBlock;
                    int meshIndex = meshBlock.Meshes.Length;
                    meshBlock.Meshes = meshBlock.Meshes.Append(importedMesh.OriginalMesh).ToArray();

                    // The selected geometry's local transform is copied to the new part.
                    var transform = new NuTransformMtx(selectedGeo.Transform);
                    int transformIndex = display.TransformMtxs.Count;
                    display.TransformMtxs.Add(transform);

                    // The display list can end with an End command. Insert the new
                    // state/mesh commands immediately before it, otherwise game-side
                    // readers may stop at End and ignore the appended geometry.
                    int insertionIndex = display.DisplayItems.FindLastIndex(
                        item => item.Command == DisplayCommand.End);
                    if (insertionIndex < 0)
                        insertionIndex = display.DisplayItems.Count;

                    display.DisplayItems.Insert(insertionIndex++, new NuDefunctDisplayItem
                    {
                        Command = DisplayCommand.Material,
                        Index = (uint)materialIndex
                    });
                    // Diagnostic: the supplied LCU PSID 0x17 source display list has no
                    // LightMap (0xB0) commands. Do not inject a new command for this test.
                    // The new part therefore inherits the display list's existing lightmap state.
                    display.DisplayItems.Insert(insertionIndex++, new NuDefunctDisplayItem
                    {
                        Command = DisplayCommand.Matrix,
                        Index = (uint)transformIndex
                    });

                    // For legacy PSID scenes, OldGeometryIndex refers to the index
                    // of the Mesh command in DisplayItems, not the HSEM mesh index.
                    int geometryCommandIndex = insertionIndex;
                    display.DisplayItems.Insert(insertionIndex, new NuDefunctDisplayItem
                    {
                        Command = DisplayCommand.Mesh,
                        Index = (uint)meshIndex
                    });

                    var clipItem = new NuClipItem
                    {
                        OldGeometryIndex = geometryCommandIndex,
                        OldMaterialIndex = materialIndex,
                        MaterialIndex = (short)materialIndex
                    };

                    // Commit the material to both representations only after the new
                    // display-list and clip references have been prepared.
                    materialBlock.Materials = materialBlock.Materials
                        .Append(clonedMaterial.Original)
                        .ToArray();

                    // LCU's legacy LTMU 0xB2 layout requires the first inline
                    // material's shader_Version word to match the post-append
                    // material count. This was verified against the supplied
                    // original files and a game-accepted one-byte GHG repair.
                    // Keep UnsureLcu unchanged; it is a separate trailing field.
                    if (materialBlock.Version == 0xB2 && materialBlock.Materials.Length > 0)
                    {
                        if (materialBlock.Materials[0] == null)
                            throw new InvalidOperationException("The first LTMU material is missing.");

                        materialBlock.Materials[0].shader_Version = (uint)materialBlock.Materials.Length;
                    }

                    editorScene.Materials.Add(clonedMaterial);

                    clip.Original.Elements = (clip.Original.Elements ?? Array.Empty<NuClipItem>())
                        .Append(clipItem)
                        .ToArray();

                    var added = new EditorGeometryObject
                    {
                        Name = $"Added Mesh Part {meshIndex}",
                        Parent = clip,
                        Original = clipItem,
                        OriginalTransform = transform,
                        CanEditTransform = true,
                        Transform = selectedGeo.Transform,
                        Mesh = importedMesh,
                        HighestDetail = selectedGeo.HighestDetail,
                        Lightmap = selectedGeo.Lightmap
                    };
                    added.Material = clonedMaterial;
                    clip.Elements.Add(added);

                    Dispatcher.UIThread.Post(() => Controller.SelectedHierarchyObject = added);
                }
                catch (Exception ex)
                {
                    Controller.ShowMessageDialog("Could not add mesh part", [ex.Message]);
                }
            });
        }

        /// <summary>
        /// Removes a geometry from its clip. The mesh/display-list resources are
        /// intentionally retained as unreferenced records to avoid shifting indices
        /// used elsewhere in the scene.
        /// </summary>
        public void DeleteMesh()
        {
            var selectedGeo = Controller.SelectedGeometry;
            if (selectedGeo?.Parent == null) return;

            var clip = selectedGeo.Parent;
            if (clip.Original == null || selectedGeo.Original == null)
            {
                Controller.ShowMessageDialog("Could not delete mesh part", ["The selected geometry has no original serialized clip entry."]);
                return;
            }

            clip.Elements.Remove(selectedGeo);
            clip.Original.Elements = (clip.Original.Elements ?? Array.Empty<NuClipItem>())
                .Where(item => !ReferenceEquals(item, selectedGeo.Original))
                .ToArray();

            // Select the owning scene object after deletion; this also clears the
            // stale geometry selection from the inspector.
            Controller.SelectedHierarchyObject = clip.Parent;
        }

        private static bool MeshHasColorSet0(RenderMesh mesh)
        {
            return mesh?.VertexBuffers != null && mesh.VertexBuffers.Any(
                buffer => buffer?.Attributes != null && buffer.Attributes.Any(
                    attribute => attribute.Variable == VertexDefinitionVariableEnum.colorSet0));
        }

        private static EditorMaterial CloneEditorMaterial(
            EditorMaterial source,
            EditorScene editorScene,
            NuMaterialDataBlock materialBlock,
            int newMaterialIndex)
        {
            if (source?.Original == null)
                throw new InvalidOperationException("The selected geometry has no source material to clone.");

            NuMaterialData clonedData = CloneMaterialDataThroughSchema(source.Original, materialBlock);

            // Create a new editor wrapper over the independent serialized data. Texture
            // resources are intentionally shared by index, just as they are for existing
            // materials; edits to this material's parameters remain independent.
            return new EditorMaterial(clonedData, editorScene.Textures.ToList())
            {
                OriginalIndex = newMaterialIndex,
                Fingerprint = source.Fingerprint,
                FingerprintChanged = source.FingerprintChanged,
                Opaque = source.Opaque,
                SortLast = source.SortLast,
                VertexControlledTint = source.VertexControlledTint,
                ShowDebugSpheres = source.ShowDebugSpheres
            };
        }

        /// <summary>
        /// Clones a material by writing and reading its versioned GHG payload using
        /// NuMaterialData.Handle. This preserves exactly the fields understood by the
        /// format serializer and produces independent arrays/collections without
        /// reflection-based copying of private or runtime-only state.
        /// </summary>
        private static NuMaterialData CloneMaterialDataThroughSchema(
            NuMaterialData source,
            NuMaterialDataBlock owner)
        {
            if (source == null)
                throw new ArgumentNullException(nameof(source));
            if (owner == null)
                throw new ArgumentNullException(nameof(owner));
            if (source.Version != owner.Version)
                throw new InvalidOperationException(
                    $"Material version 0x{source.Version:X} does not match its block version 0x{owner.Version:X}.");
            if (owner.Version > 0xF8)
                throw new NotSupportedException(
                    $"Material block version 0x{owner.Version:X} uses nested material references; only the legacy LCU material layout is supported by this clone test.");
            if (source is not NuMaterialData_E0)
                throw new NotSupportedException(
                    $"Material data type '{source.GetType().FullName}' is not supported by the schema clone test.");

            using RawFile buffer = new RawFile(new MemoryStream());

            // Serialize the source exactly as the current GHG writer serializes a
            // material record in this legacy block format.
            SchemaSerializer writer = new SchemaSerializer(buffer, true);
            source.Handle(writer, owner.Version);
            long serializedLength = buffer.fileStream.Position;

            // Parse the payload into a fresh object. Parent must point to the owning
            // material block, as it does on materials parsed from the original GHG.
            buffer.fileStream.Position = 0;
            NuMaterialData_E0 clone = new NuMaterialData_E0
            {
                Version = source.Version,
                Parent = owner
            };
            SchemaSerializer reader = new SchemaSerializer(buffer, false);
            clone.Handle(reader, owner.Version);

            if (buffer.fileStream.Position != serializedLength)
                throw new InvalidOperationException(
                    $"Material clone round-trip consumed {buffer.fileStream.Position} of {serializedLength} serialized bytes.");

            return clone;
        }

        private static NuRenderMesh CreateStaticMeshTemplate(NuRenderMesh source)
        {
            if (source.VertexBuffers == null || source.VertexBuffers.Length == 0)
                throw new InvalidOperationException("The selected mesh has no vertex buffers to use as an attribute template.");

            return new NuRenderMesh
            {
                VertexBuffers = source.VertexBuffers.ToArray(),
                VertexBufferFlags = source.VertexBufferFlags?.ToArray() ?? new uint[source.VertexBuffers.Length],
                VertexBufferOffsets = source.VertexBufferOffsets?.ToArray() ?? new int[source.VertexBuffers.Length],
                // The new imported part is static geometry. Do not copy skinning,
                // blend-shape or depth-only buffers from the source part.
                FastBlendVBs = null,
                FastBlendFlags = null,
                FastBlendOffsets = null,
                Indices = source.Indices?.ToArray() ?? Array.Empty<ushort>(),
                IndicesFlags = source.IndicesFlags,
                VerticesBase = 0,
                VerticesCount = 0,
                IndicesBase = 0,
                IndicesCount = 0,
                VbInstBits = 0,
                SkinMtxMap = new List<byte>(),
                Shape = null,
                DefunctOptFlags = source.DefunctOptFlags,
                CentreExtents = source.CentreExtents?.ToArray() ?? new System.Numerics.Vector4[2],
                DensityDiscDiameter = source.DensityDiscDiameter,
                DepthBits = 0,
                DepthVertexBuffer = null,
                DepthVbUsedCount = 0,
                DepthIndices = null,
                DepthIndicesFlags = 0,
                DepthVerticesBase = 0,
                DepthVerticesCount = 0,
                DepthFlags = 0,
                DepthOffsets = 0,
                DepthIndicesBase = 0,
                DepthIndicesOffset = 0,
                DepthIndicesBase2 = 0
            };
        }

        public void ExportMesh(string path)
        {
            if (Controller.SelectedGeometry == null || path == null) return;

            var selectedGeo = Controller.SelectedGeometry;
            if (IsGLTF(path))
                glTFConverter.WriteObjectsToGltf([selectedGeo], path);
            else
                OBJConverter.WriteMeshToOBJ(selectedGeo.Mesh, path);
        }

        private bool IsGLTF(string path) => Path.GetExtension(path).Equals(".gltf", StringComparison.OrdinalIgnoreCase);

        public void DebugMesh()
        {
            if (Controller.SelectedGeometry == null) return;

            var selectedGeo = Controller.SelectedGeometry;
            using (RawFile file = new RawFile(@"A:\debug.hex"))
            {
                foreach (var buff in selectedGeo.Mesh.OriginalMesh.VertexBuffers)
                    buff.Write(file);

                foreach (var ind in selectedGeo.Mesh.OriginalMesh.Indices)
                    file.WriteUShort(ind, true);
            }
        }

        public List<string> RebuildMaterialVertex()
        {
            if (Controller.SelectedGeometry == null) return null;

            var selectedGeo = Controller.SelectedGeometry;
            selectedGeo.Material.Rebuild(selectedGeo.Mesh, out List<string> problems);
            selectedGeo.UpdateCompatibility();
            return problems;
        }
    }
}
