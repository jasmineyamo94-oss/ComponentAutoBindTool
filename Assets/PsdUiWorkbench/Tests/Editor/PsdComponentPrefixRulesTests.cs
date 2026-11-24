using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdComponentPrefixRulesTests
    {
        private static readonly IReadOnlyDictionary<string, string> Rules = new Dictionary<string, string>
        {
            ["Button"] = "Click", ["Image"] = "Picture", ["TmpText"] = "Label"
        };

        [Test]
        public void RegistryIsOptionalCopiesProviderValuesAndCanBeCleared()
        {
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            try
            {
                PsdComponentPrefixRules.Clear();
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.TrySplitName("Btn_Close", out _, out string untouched), Is.False);
                Assert.That(untouched, Is.EqualTo("Btn_Close"));
                Assert.That(PsdComponentPrefixRules.Compose("Close", "None"), Is.EqualTo("Close"));
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdComponentPrefixRules.Compose("Close", "Button")).Message,
                    Does.Contain("未配置"));
                var supplied = new Dictionary<string, string> { ["Button"] = "Click" };
                PsdComponentPrefixRules.Register(() => supplied);
                var frozen = PsdComponentPrefixRules.GetPrefixes();
                supplied["Button"] = "Press";
                Assert.That(frozen["Button"], Is.EqualTo("Click"));
                Assert.That(PsdComponentPrefixRules.GetPrefixes()["Button"], Is.EqualTo("Press"));
                Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)frozen).Clear());
                PsdComponentPrefixRules.Clear();
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [TestCase("I-")]
        [TestCase("1Image")]
        [TestCase("Label_Name")]
        [TestCase("")]
        public void InvalidProviderFallsBackToEmptyMapButExplicitFrozenCompositionStillRejectsIt(string prefix)
        {
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var invalidRules = new Dictionary<string, string> { ["Image"] = prefix };
            try
            {
                PsdComponentPrefixRules.Register(() => invalidRules);
                Assert.That(PsdComponentPrefixRules.Compose("Icon", "None"), Is.EqualTo("Icon"));
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("命名前缀").And.Contain("无效"));
                Assert.That(Assert.Throws<InvalidOperationException>(() =>
                    PsdComponentPrefixRules.Compose("Icon", "Image", invalidRules)).Message, Does.Contain("无效"));
                Assert.That(PsdComponentPrefixRules.TrySplitName(prefix + "_Icon", invalidRules, out _, out string semantic), Is.False);
                Assert.That(semantic, Is.EqualTo(prefix + "_Icon"));
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [Test]
        public void ThrowingOrAmbiguousProvidersAreIsolatedAndDiagnosticClearsAfterRecovery()
        {
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            try
            {
                bool fail = true;
                PsdComponentPrefixRules.Register(() => fail
                    ? throw new InvalidOperationException("Button 存在 Btn 与 Action 两条映射。")
                    : Rules);
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("组件前缀规则不可用").And.Contain("两条映射"));
                Assert.That(Assert.Throws<InvalidOperationException>(() => PsdComponentPrefixRules.Compose("Close", "Button")).Message,
                    Does.Contain("未配置"));
                Assert.That(PsdComponentPrefixRules.TrySplitName("Btn_Close", out _, out string untouched), Is.False);
                Assert.That(untouched, Is.EqualTo("Btn_Close"));
                fail = false;
                Assert.That(PsdComponentPrefixRules.GetPrefixes()["Button"], Is.EqualTo("Click"));
                Assert.That(PsdComponentPrefixRules.LastError, Is.Empty);
                PsdComponentPrefixRules.Register(() => new Dictionary<string, string>
                    { ["Button"] = "Same", ["Image"] = "Same" });
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("共用了"));
                PsdComponentPrefixRules.Clear();
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastError, Is.Empty);
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [Test]
        public void CompleteNameRulesRemainIndependentOfBrokenRoleAliasesAndAreFrozen()
        {
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            try
            {
                var all = new Dictionary<string, string> { ["Rtf"] = "Rtf", ["Img"] = "Img", ["Custom"] = "Custom" };
                PsdComponentPrefixRules.Register(() => throw new InvalidOperationException("角色别名歧义"), () => all);
                Assert.That(PsdComponentPrefixRules.GetPrefixes(), Is.Empty);
                var frozen = PsdComponentPrefixRules.GetValidationPrefixes();
                Assert.That(PsdComponentPrefixRules.LastError, Does.Contain("角色别名歧义"));
                Assert.That(PsdComponentPrefixRules.LastValidationError, Is.Empty);
                Assert.That(PsdComponentPrefixRules.TrySplitName("Rtf_Img_GoldIcon", out string prefixes, out string semantic), Is.True);
                Assert.That(prefixes, Is.EqualTo("Rtf_Img"));
                Assert.That(semantic, Is.EqualTo("GoldIcon"));
                all.Clear();
                Assert.That(PsdComponentPrefixRules.TrySplitName("Custom_Title", frozen, out _, out _), Is.True);
                PsdComponentPrefixRules.Register(() => Rules, () => throw new InvalidOperationException("完整表故障"));
                Assert.That(PsdComponentPrefixRules.GetValidationPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastValidationError, Does.Contain("完整表故障"));
                Assert.That(PsdComponentPrefixRules.GetPrefixes()["Button"], Is.EqualTo("Click"));
                Assert.That(PsdComponentPrefixRules.LastValidationError, Does.Contain("完整表故障"));
                PsdComponentPrefixRules.Clear();
                Assert.That(PsdComponentPrefixRules.GetValidationPrefixes(), Is.Empty);
                Assert.That(PsdComponentPrefixRules.LastValidationError, Is.Empty);
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [TestCase("Click_Close", "Click", "Close")]
        [TestCase("Click_Picture_Close", "Click_Picture", "Close")]
        [TestCase("Label_Title", "Label", "Title")]
        public void SplitsOnlyCompleteKnownPrefixSequences(string name, string expectedPrefixes, string expectedSemantic)
        {
            Assert.That(PsdComponentPrefixRules.TrySplitName(name, Rules, out string prefixes, out string semantic), Is.True);
            Assert.That(prefixes, Is.EqualTo(expectedPrefixes));
            Assert.That(semantic, Is.EqualTo(expectedSemantic));
        }

        [TestCase("Unknown_Close")]
        [TestCase("Click_Unknown_Close")]
        [TestCase("Btn_Close")]
        [TestCase("Click_")]
        [TestCase("_Close")]
        [TestCase("Close")]
        public void UnknownOrIncompleteNamesAreNeverPartiallyRepaired(string name)
        {
            Assert.That(PsdComponentPrefixRules.TrySplitName(name, Rules, out string prefixes, out string semantic), Is.False);
            Assert.That(prefixes, Is.Empty);
            Assert.That(semantic, Is.EqualTo(name));
        }

        [Test]
        public void LowercaseCustomPrefixesComposeAndSplitWithoutChangingCase()
        {
            var rules = new Dictionary<string, string> { ["Button"] = "button", ["TmpText"] = "label" };
            Assert.That(PsdComponentPrefixRules.Compose("Close", "Button", rules), Is.EqualTo("button_Close"));
            Assert.That(PsdComponentPrefixRules.TrySplitName("button_label_Title", rules, out string prefixes, out string semantic), Is.True);
            Assert.That(prefixes, Is.EqualTo("button_label"));
            Assert.That(semantic, Is.EqualTo("Title"));
        }

        [Test]
        public void CompositionUsesFrozenCustomRulesWithoutReadingCurrentRegistry()
        {
            Assert.That(PsdComponentPrefixRules.Compose("Close", "Button", Rules), Is.EqualTo("Click_Close"));
            Assert.That(PsdComponentPrefixRules.Compose("Title", "TmpText", Rules), Is.EqualTo("Label_Title"));
            Assert.That(PsdComponentPrefixRules.Compose("Title", "None", null), Is.EqualTo("Title"));
            Assert.Throws<InvalidOperationException>(() => PsdComponentPrefixRules.Compose("Title", "Unknown", Rules));
            Assert.Throws<InvalidOperationException>(() => PsdComponentPrefixRules.Compose("Title", "TmpText",
                new Dictionary<string, string>()));
        }
    }
}
