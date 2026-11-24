using System;
using System.Collections.Generic;
using System.Reflection;
using NUnit.Framework;
using PsdUiWorkbench.Core;

namespace PsdUiWorkbench.Tests
{
    public sealed class PsdImageRulesTests
    {
        [TestCase("ui_bg_skill")]
        [TestCase("ui_panel_inventory")]
        [TestCase("ui_icon_fire_selected_gold")]
        [TestCase("ui_frame_avatar_02")]
        [TestCase("ui_btn_close_pressed")]
        [TestCase("ui_mask_portrait")]
        [TestCase("ui_deco_title_glow")]
        public void ProfessionalResourceNamesAreAccepted(string name)
        {
            Assert.That(PsdImageNameRules.Validate(name, out string error), Is.True, error);
        }

        [TestCase(null)]
        [TestCase("")]
        [TestCase("Img_Skill")]
        [TestCase("UI_bg_skill")]
        [TestCase("ui_image_skill")]
        [TestCase("ui_bg_技能")]
        [TestCase("ui_bg_123")]
        [TestCase("ui_bg_default")]
        [TestCase("ui_bg_layer_01")]
        [TestCase("ui_bg_deadbeef")]
        [TestCase("ui_bg_image_deadbeef")]
        [TestCase("ui_bg_skill_a12bcdef")]
        [TestCase("ui_bg_skill.png")]
        [TestCase("../ui_bg_skill")]
        [TestCase("ui_bg_skill/normal")]
        [TestCase("ui_bg_skill__normal")]
        [TestCase("ui_bg_skill_")]
        public void InvalidOrUnreviewedResourceNamesAreRejected(string name)
        {
            Assert.That(PsdImageNameRules.Validate(name, out string error), Is.False);
            Assert.That(error, Is.Not.Empty);
        }

        [TestCase("ui_bg_skill", "ui_bg_skill")]
        [TestCase("Img_SkillBackground", "ui_bg_skill")]
        [TestCase("ImgSkillBackground", "ui_bg_skill")]
        [TestCase("Btn_SkillBackground", "ui_bg_skill")]
        [TestCase("SkillFrame", "ui_frame_skill")]
        [TestCase("Icon_Fire_Selected", "ui_icon_fire_selected")]
        [TestCase("InventoryPanel", "ui_panel_inventory")]
        [TestCase("Img_Skill", "ui_deco_skill")]
        [TestCase("Btn_Close", "ui_deco_close")]
        [TestCase("HTTPStatusIcon", "ui_icon_http_status")]
        [TestCase("Rtf_Img_SkillBackground", "ui_bg_skill")]
        [TestCase("RImg_SkillIcon", "ui_icon_skill")]
        [TestCase("TMTxt_SkillFrame", "ui_frame_skill")]
        [TestCase("CGroup_Img_InventoryPanel", "ui_panel_inventory")]
        [TestCase("Img_ui_bg_skill", "ui_bg_skill")]
        [TestCase("AvatarFrame_Selected_02", "ui_frame_avatar_selected_02")]
        [TestCase("GOLD_ICON", "ui_icon_gold")]
        [TestCase("TEXTURE_ICON", "ui_icon_texture")]
        [TestCase("GOLDIcon", "ui_icon_gold")]
        [TestCase("TEXTUREIcon", "ui_icon_texture")]
        [TestCase("Go_Skill", "ui_deco_skill")]
        [TestCase("Go-Skill", "ui_deco_skill")]
        [TestCase("Go Skill", "ui_deco_skill")]
        [TestCase("Img_WeaponIcon", "ui_icon_weapon")]
        [TestCase("IMGWeaponIcon", "ui_icon_weapon")]
        [TestCase("RtfImgWeaponIcon", "ui_icon_weapon")]
        [TestCase("CGroup_Rtf_Img_WeaponIcon", "ui_icon_weapon")]
        public void SuggestionsUseSyntaxNotBusinessComponentClassification(string source, string expected)
        {
            Assert.That(PsdImageNameRules.Suggest(source), Is.EqualTo(expected));
        }

        [TestCase("技能")]
        [TestCase("123")]
        [TestCase("Img_123")]
        [TestCase("Layer 1")]
        [TestCase("Background")]
        [TestCase("ui_bg_image_deadbeef")]
        [TestCase("Img_技能")]
        [TestCase("ui_bg_skill.png")]
        [TestCase("Img_123_技能")]
        [TestCase("Img_deadbeef")]
        [TestCase("Img_ui_bg_image_deadbeef")]
        [TestCase("Rtf_Img_123")]
        public void SuggestionsWithoutReliableEnglishSemanticsRemainEmpty(string source)
        {
            Assert.That(PsdImageNameRules.Suggest(source), Is.Empty);
        }

        [Test]
        public void GenericResourceTypeCanUseEnglishParentSemantics()
        {
            Assert.That(PsdImageNameRules.Suggest("Background", "SkillPanel"), Is.EqualTo("ui_bg_skill"));
            Assert.That(PsdImageNameRules.Suggest("Background", "技能"), Is.Empty);
        }

        [Test]
        public void RegisteredAutoBindPrefixesDoNotBecomeBusinessSemantics()
        {
            var provider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_provider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var validationProvider = (Func<IReadOnlyDictionary<string, string>>)typeof(PsdComponentPrefixRules)
                .GetField("_validationProvider", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            try
            {
                PsdComponentPrefixRules.Register(() => new Dictionary<string, string>
                {
                    ["Image"] = "CustomImage",
                    ["RectTransform"] = "CustomTransform"
                });
                Assert.That(PsdImageNameRules.Suggest("CustomTransform_CustomImage_SkillIcon"), Is.EqualTo("ui_icon_skill"));
                Assert.That(PsdImageNameRules.Suggest("CustomImage_123"), Is.Empty);
                Assert.That(PsdImageNameRules.Suggest("CustomImage_技能"), Is.Empty);
            }
            finally
            {
                if (provider == null) PsdComponentPrefixRules.Clear();
                else PsdComponentPrefixRules.Register(provider, validationProvider);
            }
        }

        [Test]
        public void IdenticalExportsShareIdentityButIncompatibleSliceBordersDoNot()
        {
            var pixels = new PsdImagePixels(5, 4, new byte[5 * 4 * 4]);
            var first = PsdImageNineSliceProcessor.Process(pixels, PsdImageNineSliceMode.Manual,
                false, new PsdImageBorder(1, 1, 1, 1));
            var second = PsdImageNineSliceProcessor.Process(new PsdImagePixels(5, 4, pixels.Rgba),
                PsdImageNineSliceMode.Manual, false, new PsdImageBorder(1, 1, 1, 1));
            var incompatible = PsdImageNineSliceProcessor.Process(pixels, PsdImageNineSliceMode.Manual,
                false, new PsdImageBorder(2, 1, 1, 1));
            string identity = PsdImageFingerprint.Compute(first.Pixels, first.Border, first.IsSliced);
            Assert.That(PsdImageFingerprint.Compute(second.Pixels, second.Border, second.IsSliced), Is.EqualTo(identity));
            Assert.That(PsdImageFingerprint.Compute(incompatible.Pixels, incompatible.Border, incompatible.IsSliced), Is.Not.EqualTo(identity));
        }

        [Test]
        public void FingerprintIsDeterministicAndIncludesInvisibleRgbAndEveryPixel()
        {
            var pixels = new PsdImagePixels(2, 1, new byte[] { 10, 20, 30, 0, 40, 50, 60, 255 });
            string fingerprint = PsdImageFingerprint.Compute(pixels, default, false);
            Assert.That(fingerprint, Does.Match("^[0-9a-f]{64}$"));
            Assert.That(PsdImageFingerprint.Compute(new PsdImagePixels(2, 1, pixels.Rgba), default, false), Is.EqualTo(fingerprint));
            var invisibleChange = (byte[])pixels.Rgba.Clone();
            invisibleChange[0]++;
            Assert.That(PsdImageFingerprint.Compute(new PsdImagePixels(2, 1, invisibleChange), default, false), Is.Not.EqualTo(fingerprint));
            var lastPixelChange = (byte[])pixels.Rgba.Clone();
            lastPixelChange[7]--;
            Assert.That(PsdImageFingerprint.Compute(new PsdImagePixels(2, 1, lastPixelChange), default, false), Is.Not.EqualTo(fingerprint));
        }

        [Test]
        public void FingerprintSeparatesDimensionsBordersAndRenderingMode()
        {
            byte[] rgba = { 1, 2, 3, 4, 5, 6, 7, 8 };
            var pixels = new PsdImagePixels(2, 1, rgba);
            string simple = PsdImageFingerprint.Compute(pixels, default, false);
            Assert.That(PsdImageFingerprint.Compute(new PsdImagePixels(1, 2, rgba), default, false), Is.Not.EqualTo(simple));
            Assert.That(PsdImageFingerprint.Compute(pixels, default, true), Is.Not.EqualTo(simple));
            var borders = new[] { new PsdImageBorder(1, 0, 0, 0), new PsdImageBorder(0, 1, 0, 0),
                new PsdImageBorder(0, 0, 1, 0), new PsdImageBorder(0, 0, 0, 1) };
            var fingerprints = new System.Collections.Generic.HashSet<string> { simple };
            foreach (var border in borders)
                Assert.That(fingerprints.Add(PsdImageFingerprint.Compute(pixels, border, false)), Is.True);
        }

        [Test]
        public void FingerprintRejectsMissingPixels()
        {
            Assert.Throws<ArgumentNullException>(() => PsdImageFingerprint.Compute(null, default, false));
        }
    }
}
