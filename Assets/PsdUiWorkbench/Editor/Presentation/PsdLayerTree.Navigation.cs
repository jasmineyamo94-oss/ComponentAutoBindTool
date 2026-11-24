using System;
using System.Collections.Generic;
using System.Linq;
using PsdUiWorkbench.Core;
using UnityEngine.UIElements;

namespace PsdUiWorkbench.Presentation
{
    public sealed partial class PsdLayerTree
    {
        private const string NavigationHighlightClass = "layer-navigation-highlight";
        private static readonly IReadOnlyList<int> NoLocatedNodes = Array.AsReadOnly(new int[0]);
        private readonly HashSet<int> _locatedNodes = new HashSet<int>();
        private IReadOnlyList<int> _locatedNodeIds = NoLocatedNodes;
        private PsdDocumentSnapshot _navigationDocument;
        private int _navigationVersion;
        private IVisualElementScheduledItem _navigationScroll;
        private IVisualElementScheduledItem _navigationHighlightExpiry;

        public IReadOnlyList<int> LocatedNodeIds => _locatedNodeIds;

        public bool RevealNodes(IReadOnlyList<int> ids, int? primaryId = null, bool highlight = true)
        {
            var session = _session;
            var document = session?.Document;
            var navigationPanel = panel;
            if (ids == null || ids.Count == 0 || document == null || document != _navigationDocument ||
                navigationPanel == null) return false;

            var targets = ids.Distinct().ToArray();
            if (targets.Any(id => document.Find(id) == null) ||
                primaryId.HasValue && !targets.Contains(primaryId.Value)) return false;
            int primary = primaryId ?? targets[0];
            var ancestors = new List<int>();
            var expanded = new HashSet<int>();
            foreach (int id in targets)
            {
                var path = new Stack<int>();
                var visited = new HashSet<int> { id };
                var node = document.Find(id);
                while (node.ParentId is int parent)
                {
                    if (!visited.Add(parent)) return false;
                    node = document.Find(parent);
                    if (node == null) return false;
                    path.Push(parent);
                }
                foreach (int ancestor in path)
                    if (expanded.Add(ancestor)) ancestors.Add(ancestor);
            }

            long context = session.ContextVersion;
            InvalidateNodeNavigation();
            int version = _navigationVersion;
            ExpandItem(_documentRootId);
            foreach (int ancestor in ancestors)
            {
                if (!IsNavigationCurrent(session, document, context, version, navigationPanel)) return false;
                ExpandItem(ancestor);
            }
            if (!IsNavigationCurrent(session, document, context, version, navigationPanel)) return false;
            // 主节点放在最后，沿用工作台以最后一个选择作为画布聚焦节点的约定。
            SetSelectionById(targets.Where(id => id != primary).Concat(new[] { primary }));
            if (!IsNavigationCurrent(session, document, context, version, navigationPanel)) return true;
            ScrollToItemById(primary);
            _navigationScroll = schedule.Execute(() =>
            {
                if (IsNavigationCurrent(session, document, context, version, navigationPanel))
                    ScrollToItemById(primary);
            });

            if (highlight)
            {
                _locatedNodes.UnionWith(targets);
                _locatedNodeIds = Array.AsReadOnly(targets);
                RefreshNavigationHighlights();
                _navigationHighlightExpiry = schedule.Execute(() =>
                {
                    if (version == _navigationVersion) ClearNavigationHighlights();
                }).StartingIn(1500);
            }
            return true;
        }

        private bool IsNavigationCurrent(PsdSession session, PsdDocumentSnapshot document, long context,
            int version, IPanel navigationPanel)
            => _session == session && session.Document == document && _navigationDocument == document &&
                session.ContextVersion == context && version == _navigationVersion &&
                panel != null && panel == navigationPanel;

        private void BindNavigationHighlight(VisualElement element, int? id)
            => element.EnableInClassList(NavigationHighlightClass, id.HasValue && _locatedNodes.Contains(id.Value));

        private void RefreshNavigationHighlights()
        {
            foreach (var element in this.Query<VisualElement>(className: "layer-name-cell").ToList())
                BindNavigationHighlight(element, element.userData is int id ? id : (int?)null);
        }

        private void ClearNavigationHighlights()
        {
            _locatedNodes.Clear();
            _locatedNodeIds = NoLocatedNodes;
            RefreshNavigationHighlights();
        }

        private void InvalidateNodeNavigation()
        {
            ++_navigationVersion;
            _navigationScroll?.Pause();
            _navigationScroll = null;
            _navigationHighlightExpiry?.Pause();
            _navigationHighlightExpiry = null;
            ClearNavigationHighlights();
        }
    }
}
