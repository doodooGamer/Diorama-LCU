using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Diorama.Rendering;
using Diorama.UI.ViewModels;

namespace Diorama;

public class GeometryInspector : TemplatedControl
{
    private InspectorPanelViewModel viewmodel;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        var replaceMeshButton = e.NameScope.Find<Button>("ReplaceMesh");
        if (replaceMeshButton != null)
            replaceMeshButton.Click += ReplaceMeshClick;

        var addMeshPartButton = e.NameScope.Find<Button>("AddMeshPart");
        if (addMeshPartButton != null)
            addMeshPartButton.Click += AddMeshPartClick;

        var deleteMeshPartButton = e.NameScope.Find<Button>("DeleteMeshPart");
        if (deleteMeshPartButton != null)
            deleteMeshPartButton.Click += DeleteMeshPartClick;

        var exportMeshButton = e.NameScope.Find<Button>("ExportMesh");
        if (exportMeshButton != null)
            exportMeshButton.Click += ExportMeshClick;

        var debugMeshButton = e.NameScope.Find<Button>("DebugMesh");
        if (debugMeshButton != null)
        {
#if DEBUG
            debugMeshButton.IsVisible = true;
#else
            debugMeshButton.IsVisible = false;
#endif
            debugMeshButton.Click += DebugMeshClick;
        }

        InspectorPanel ancestor = this.FindAncestorOfType<InspectorPanel>();
        if (ancestor != null && ancestor.DataContext is InspectorPanelViewModel vm)
            viewmodel = vm;
    }

    private void DebugMeshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        viewmodel?.DebugMesh();
    }

    private async void ReplaceMeshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null || viewmodel == null) return;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Replace Mesh",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("OBJ files") { Patterns = new[] { "*.obj", "*.OBJ" } },
                new FilePickerFileType("glTF files") { Patterns = new[] { "*.gltf", "*.GLTF" } }
            }
        });

        var path = files.FirstOrDefault()?.Path.LocalPath;
        viewmodel.ReplaceMesh(path);
    }

    private async void AddMeshPartClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null || viewmodel == null) return;

        var files = await window.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Add Mesh Part (OBJ/glTF)",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("OBJ files") { Patterns = new[] { "*.obj", "*.OBJ" } },
                new FilePickerFileType("glTF files") { Patterns = new[] { "*.gltf", "*.GLTF" } }
            }
        });

        var path = files.FirstOrDefault()?.Path.LocalPath;
        viewmodel.AddMesh(path);
    }

    private void DeleteMeshPartClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        viewmodel?.DeleteMesh();
    }

    private async void ExportMeshClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var window = TopLevel.GetTopLevel(this) as Window;
        if (window == null || viewmodel == null) return;

        var obj = new FilePickerFileType("OBJ file") { Patterns = new[] { "*.obj", "*.OBJ" } };
        var gltf = new FilePickerFileType("glTF file") { Patterns = new[] { "*.gltf", "*.GLTF" } };

        var file = await window.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Mesh",
            FileTypeChoices = new[] { obj, gltf },
            SuggestedFileType = obj,
        });

        viewmodel.ExportMesh(file?.Path.LocalPath);
    }
}
