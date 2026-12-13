using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Markup.Xaml;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Diorama.Core.Filetypes.GSC.Components;
using Diorama.Core.Filetypes.TEXTURES;
using Diorama.Rendering;
using Diorama.UI.ViewModels;
using Diorama.UI.Windows;

namespace Diorama;

public partial class EditTexturesWindow : ModalWindow
{
    public EditTexturesWindow() : base("Edit Textures")
    {
        InitializeComponent();
    }

    public EditTexturesWindow(EditTexturesViewModel viewModel) : this()
    {
        DataContext = viewModel;
        PART_MainTexture.OnClick += OnTextureButtonClick;
        AddNewTexture.Click += AddNewTexture_Click;
        RemoveTexture.Click += RemoveTexture_Click;
    }

    private async void OnTextureButtonClick()
    {
        if (StorageProvider == null)
            throw new Exception("Unable to access filesystem");

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Replace DDS Image",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("DDS files") { Patterns = new[] { "*.DDS" } }
            }
        });

        if (files.Count > 0 && DataContext is EditTexturesViewModel vm)
        {
            string filePath = files[0].Path.LocalPath;

            NuTexture texture = NuTexture.Load(filePath, vm.Texture.Original.Header);

            // Standard DDS files leave DDS_HEADER.dwCaps4 empty. LCU legacy
            // NXG_TEXTURES v1 images require the original "NU2T" caps4 signature.
            // Apply it to both the parsed fields and the bytes that will be written.
            if (vm.TextureSetVersion == 1)
            {
                texture.ApplyLegacyLcuDdsSignature();
            }

            // LCU's legacy TextureSet version 1 stores embedded DDS payloads only
            // when the texture header has a non-empty Path. A newly added slot has
            // an empty Path by default, so without assigning a stable .nut name the
            // writer silently omits the imported DDS bytes. ResourceId must also be
            // cleared when replacing an external TPage slot with an embedded DDS.
            if (vm.TextureSetVersion == 1 && string.IsNullOrWhiteSpace(texture.Header.Path))
            {
                texture.Header.Path = CreateUniqueLegacyTexturePath(vm, filePath);
                texture.Header.ResourceId = 0;
            }

            var tex = vm.Texture;

            if (vm.TextureSetVersion == 1 && !string.IsNullOrWhiteSpace(texture.Header.Path))
            {
                // In version 1, Header.Name is not serialized. GscName is the GHG
                // metadata string, so preserve the real legacy path instead of the
                // default "UnnamedImage" value.
                tex.GscName = texture.Header.Path;
                if (string.IsNullOrWhiteSpace(texture.Header.Name) ||
                    texture.Header.Name == NuTexGenHdr.DefaultName)
                {
                    texture.Header.Name = Path.GetFileNameWithoutExtension(texture.Header.Path);
                }
            }

            int slot = TexturePicker.GetSlot(vm.Texture);

            TexturePicker.SetSlot(slot, RenderTexture.GetWhiteTexture()); // trigger re-draw

            RenderService.Current.Enqueue(() =>
            {
                tex.Reload(texture);
                TexturePicker.SetSlot(slot, vm.Texture);
                PART_MainTexture.Reload();
                //vm.Texture = tex;
                //TexturePicker.RefreshTexture(vm.Texture);
            });
        }
    }

    private static string CreateUniqueLegacyTexturePath(EditTexturesViewModel vm, string ddsFilePath)
    {
        string baseName = Path.GetFileNameWithoutExtension(ddsFilePath);
        char[] safeChars = baseName
            .Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-'
                ? char.ToLowerInvariant(c)
                : '_')
            .ToArray();

        baseName = new string(safeChars).Trim('_');
        if (string.IsNullOrWhiteSpace(baseName))
            baseName = "diorama_texture";

        HashSet<string> existingPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (RenderTexture item in vm.Textures)
        {
            if (item == null || item == vm.Texture)
                continue;

            string existingPath = item.Original?.Header?.Path ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(existingPath))
                existingPaths.Add(existingPath.Replace('\\', '/'));

            if (!string.IsNullOrWhiteSpace(item.GscName))
                existingPaths.Add(item.GscName.Replace('\\', '/'));
        }

        string candidate = $"project_kestrel/kestrel_images_nut/diorama_added/{baseName}.nut";
        int suffix = 2;
        while (existingPaths.Contains(candidate))
            candidate = $"project_kestrel/kestrel_images_nut/diorama_added/{baseName}_{suffix++}.nut";

        return candidate;
    }

    private void AddNewTexture_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not EditTexturesViewModel vm)
            return;

        RenderService.Current.Enqueue(() =>
        {
            NuTexGenHdr texHdr = new NuTexGenHdr();
            texHdr.RandomiseChecksum();
            NuTexture tex = new NuTexture()
            {
                Header = texHdr
            };

            RenderTexture newTexture = RenderTexture.FromNuTexture(tex);
            if (vm.TextureSetVersion == 1)
            {
                // The legacy name is assigned when the user imports its DDS.
                // Do not let the default "UnnamedImage" be written to GHG metadata.
                newTexture.GscName = string.Empty;
            }

            Dispatcher.UIThread.Post(() =>
            {
                vm.Textures.Add(newTexture);
                vm.Texture = newTexture;
                TexturePicker.ApplyFilter();
                TexturePicker.MakeVisible(vm.Textures.Count - 1);
            });
        });
    }

    private void RemoveTexture_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (DataContext is not EditTexturesViewModel vm || vm.Texture == null)
            return;

        var tex = vm.Texture;

        int index = vm.Textures.IndexOf(tex);

        vm.Textures.Remove(tex);

        vm.Texture = null;

        TexturePicker.ApplyFilter();

        TexturePicker.MakeVisible(index);

        tex.Delete();
    }
}