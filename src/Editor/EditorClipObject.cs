using Diorama.Core.Filetypes.GSC.Components;
using Diorama.Rendering;
using Diorama.Rendering.Shaders;
using System.Collections.ObjectModel;

namespace Diorama.Editor
{
    public class EditorClipObject
    {
        public EditorSceneObject Parent;

        public EditorScene SceneOwner { get; set; }

        // The serialized clip that this editor object came from. Keeping this link
        // lets part additions/deletions update the actual GHG/GSC data.
        public NuClipObject Original { get; set; }

        // Observable so the hierarchy refreshes as parts are added or removed.
        public ObservableCollection<EditorGeometryObject> Elements { get; } = new();

        public void AddRenderables(RenderContext ctx)
        {
            foreach (var geo in Elements)
                geo.AddRenderables(ctx);
        }

        public void Draw(Shader shader, RenderContext ctx)
        {
            foreach (var geo in Elements)
                geo.Draw(shader, ctx);
        }

        public void Draw(Shader shader)
        {
            foreach (var geo in Elements)
                geo.Draw(shader);
        }
    }
}
