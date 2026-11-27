using System.Collections.Generic;
using System.Linq;

namespace PsdUiWorkbench.Core
{
    public sealed class PsdExportState
    {
        private readonly HashSet<int> _excluded;
        private readonly HashSet<int> _imagePlaceholders;
        private readonly HashSet<int> _scrollLists;
        public IReadOnlyList<int> ExcludedLayerIds { get; }
        public IReadOnlyList<int> ImagePlaceholderLayerIds { get; }
        public IReadOnlyList<int> ScrollListLayerIds { get; }

        public PsdExportState(IEnumerable<int> excludedLayerIds = null, IEnumerable<int> imagePlaceholderLayerIds = null,
            IEnumerable<int> scrollListLayerIds = null)
        {
            _excluded = new HashSet<int>(excludedLayerIds ?? Enumerable.Empty<int>());
            ExcludedLayerIds = System.Array.AsReadOnly(_excluded.OrderBy(id => id).ToArray());
            _imagePlaceholders = new HashSet<int>(imagePlaceholderLayerIds ?? Enumerable.Empty<int>());
            ImagePlaceholderLayerIds = System.Array.AsReadOnly(_imagePlaceholders.OrderBy(id => id).ToArray());
            _scrollLists = new HashSet<int>(scrollListLayerIds ?? Enumerable.Empty<int>());
            ScrollListLayerIds = System.Array.AsReadOnly(_scrollLists.OrderBy(id => id).ToArray());
        }

        public bool IsImagePlaceholder(int id) => _imagePlaceholders.Contains(id);
        public bool IsScrollList(int id) => _scrollLists.Contains(id);

        public bool Allows(PsdDocumentSnapshot document, int id)
        {
            var node = document?.Find(id);
            if (node == null) return false;
            for (var current = node; current != null; current = current.ParentId.HasValue ? document.Find(current.ParentId.Value) : null)
                if (_excluded.Contains(current.Id)) return false;
            return true;
        }
    }
}
