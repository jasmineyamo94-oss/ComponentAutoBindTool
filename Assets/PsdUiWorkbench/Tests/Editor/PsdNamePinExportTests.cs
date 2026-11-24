using System.Collections.Generic;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdNamePinExportTests
    {
        private static PsdSession Session()
        {
            var session = new PsdSession();
            session.Refresh(new PsdDocumentSnapshot("pin-export-memory", 100, 100, new[]
            {
                new PsdNode(1, null, "ExcludedGroup", true, false, true, false, "", new PixelRect(), 0),
                new PsdNode(2, 1, "Child", false, true, true, false, "sprite2", new PixelRect(0, 0, 20, 20), 1),
                new PsdNode(3, 1, "Nested", true, false, true, false, "", new PixelRect(), 2),
                new PsdNode(4, 3, "NestedChild", false, true, true, false, "sprite4", new PixelRect(0, 20, 20, 20), 3),
                new PsdNode(5, null, "Eligible", false, true, true, false, "sprite5", new PixelRect(20, 0, 20, 20), 4)
            }));
            return session;
        }

        [Test]
        public void ExcludedParentPreventsPinsOnItselfAndDescendantsWhileMixedBatchPinsEligibleNodes()
        {
            var session = Session();
            session.SetNodeExportable(1, false);
            Assert.That(session.SetNodesNamePinned(new[] { 1, 2, 3, 4 }, true), Is.False,
                "父级排除必须阻止整个子树新增固定。");
            Assert.That(session.CaptureNames().PinnedIds, Is.Empty);
            Assert.That(session.SetNodesNamePinned(new[] { 1, 2, 3, 4, 5 }, true), Is.True);
            Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 5 }),
                "混合批次只处理有效导出范围，不应因包含排除项而整批失败。");
        }

        [Test]
        public void ExclusionSuspendsExistingPinWithoutDeletingItsProtectionAndAllowsExplicitRemoval()
        {
            var session = Session();
            session.SetNodesNamePinned(new[] { 2 }, true);
            session.SetNodeExportable(1, false);
            Assert.That(session.IsNodeNamePinned(2), Is.False);
            Assert.That(session.CaptureNames().IsPinned(2), Is.True,
                "导出开关不应破坏已保存的确认记录。");
            session.SetNodeExportable(1, true);
            Assert.That(session.IsNodeNamePinned(2), Is.True);
            session.SetNodeExportable(1, false);
            Assert.That(session.SetNodesNamePinned(new[] { 2 }, false), Is.True);
            session.SetNodeExportable(1, true);
            Assert.That(session.IsNodeNamePinned(2), Is.False);
        }

        [Test]
        public void AutomaticPinDoesNotMarkExcludedNodesEvenWhenTheyAreManuallyRenamed()
        {
            var session = Session();
            session.SetNodeExportable(1, false);
            Assert.That(session.SetNodeNames(new Dictionary<int, string> { [2] = "Manual", [5] = "Confirmed" }, true), Is.True);
            Assert.That(session.GetNodeName(2), Is.EqualTo("Manual"), "手动命名仍独立于导出开关。");
            Assert.That(session.CaptureNames().PinnedIds, Is.EquivalentTo(new[] { 5 }));
        }
    }
}
