using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Diorama.Editor
{
    public class EditorLodGroup : IHierarchySelectable, INotifyPropertyChanged
    {
        private readonly ObservableCollection<IHierarchySelectable> children = new();
        private EditorClipObject clipObject;
        private ObservableCollection<EditorClipObject> spare = new();

        public string Name => $"LOD Group {Index}";
        public IEnumerable<IHierarchySelectable> Children => children;

        public EditorClipObject ClipObject
        {
            get => clipObject;
            set
            {
                if (clipObject == value) return;
                Unsubscribe(clipObject);
                clipObject = value;
                Subscribe(clipObject);
                RebuildChildren();
                OnPropertyChanged();
                OnPropertyChanged(nameof(Children));
            }
        }

        public ObservableCollection<EditorClipObject> Spare
        {
            get => spare;
            set
            {
                if (spare == value) return;
                if (spare != null)
                {
                    spare.CollectionChanged -= Spare_CollectionChanged;
                    foreach (var clip in spare) Unsubscribe(clip);
                }
                spare = value ?? new ObservableCollection<EditorClipObject>();
                spare.CollectionChanged += Spare_CollectionChanged;
                foreach (var clip in spare) Subscribe(clip);
                RebuildChildren();
                OnPropertyChanged();
                OnPropertyChanged(nameof(Children));
            }
        }

        public int Index { get; set; }
        public float FadeDistance { get; set; }

        private bool isActive;
        /// <summary>True when the camera-distance logic currently selects this LOD.</summary>
        public bool IsActive
        {
            get => isActive;
            set
            {
                if (isActive == value) return;
                isActive = value;
                OnPropertyChanged();
            }
        }

        private bool isVisible = true;
        /// <summary>
        /// Controls whether this LOD may be drawn in the viewport.
        /// This is an editor-only visibility flag and is not written to the GSC/GHG.
        /// </summary>
        public bool IsVisible
        {
            get => isVisible;
            set
            {
                if (isVisible == value) return;
                isVisible = value;
                OnPropertyChanged();
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? name = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        public EditorLodGroup(int index)
        {
            Index = index;
            spare.CollectionChanged += Spare_CollectionChanged;
        }

        private void Spare_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.OldItems != null)
                foreach (EditorClipObject clip in e.OldItems) Unsubscribe(clip);
            if (e.NewItems != null)
                foreach (EditorClipObject clip in e.NewItems) Subscribe(clip);
            RebuildChildren();
        }

        private void Subscribe(EditorClipObject? clip)
        {
            if (clip != null) clip.Elements.CollectionChanged += ClipElements_CollectionChanged;
        }

        private void Unsubscribe(EditorClipObject? clip)
        {
            if (clip != null) clip.Elements.CollectionChanged -= ClipElements_CollectionChanged;
        }

        private void ClipElements_CollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            RebuildChildren();
        }

        private void RebuildChildren()
        {
            children.Clear();
            var seen = new HashSet<EditorGeometryObject>();
            if (clipObject != null)
                foreach (var geometry in clipObject.Elements)
                    if (seen.Add(geometry)) children.Add(geometry);

            foreach (var clip in spare)
                if (clip != null)
                    foreach (var geometry in clip.Elements)
                        if (seen.Add(geometry)) children.Add(geometry);
        }
    }
}
