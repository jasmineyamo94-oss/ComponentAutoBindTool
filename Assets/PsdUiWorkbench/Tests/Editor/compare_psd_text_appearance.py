"""离线比较同坐标文字字面、逐行布局与轮廓；保留历史固定样本入口。"""
import argparse
import json
from pathlib import Path
from functools import lru_cache

import numpy as np
from PIL import Image, ImageDraw
from scipy.ndimage import binary_erosion, distance_transform_edt
from psd_reference_image import load_reference, describe_reference, prepare_comparison, COMPARISON_BACKGROUND
from export_photoshop_effect_probe import calibration_path, digest


ROOT = Path("Assets/PsdUiWorkbench/Documentation/PsdTextAudit")
FOLDER = ROOT / "StrokeDiagnosis"


def masks(image, job):
    x, y, w, h = job["rasterRect"]
    rgb = np.asarray(image.crop((x - 7, y - 7, x + w + 7, y + h + 7)))[:, :, :3].astype(float)
    fill = np.linalg.norm(rgb - np.asarray(job["color"][:3]) * 255, axis=2) < 40
    distance = distance_transform_edt(~fill)
    black = (rgb.max(axis=2) < 15) & (distance < 8)
    return fill, black


def iou(a, b):
    return float((a & b).sum() / max(1, (a | b).sum()))


def shift_mask(mask, dx, dy):
    """平移仅用于定位误差诊断，离开图像的像素丢弃，不循环到另一侧。"""
    result = np.zeros_like(mask)
    height, width = mask.shape
    if abs(dx) >= width or abs(dy) >= height:
        return result
    result[max(0, dy):min(height, height+dy), max(0, dx):min(width, width+dx)] = \
        mask[max(0, -dy):min(height, height-dy), max(0, -dx):min(width, width-dx)]
    return result


def compare(path, reference_path=None):
    reference, actual = prepare_comparison(load_reference(reference_path), path)
    if reference.size != (1080, 2400):
        raise ValueError("当前战斗 PSD 的固定裁剪要求画布为 1080×2400")
    jobs = json.loads((ROOT / "inventory.json").read_text(encoding="utf-8"))["jobs"]
    rows = []
    for job in jobs:
        if not job["eligibleForToxiaProbe"]:
            continue
        rf, rb = masks(reference, job)
        af, ab = masks(actual, job)
        if not rf.any() or not rb.any():
            raise ValueError(f"参考图层 {job['id']} 没有可比较的填充或黑描边像素")
        shifts = [(iou(rf, shift_mask(af, dx, dy)), dx, dy)
                  for dy in range(-2, 3) for dx in range(-2, 3)]
        best = max(shifts)
        rows.append(dict(id=job["id"], text=job["text"], fillRatio=float(af.sum()/rf.sum()),
                         blackRatio=float(ab.sum()/rb.sum()), fillIoU=iou(rf, af), blackIoU=iou(rb, ab),
                         bestShiftFillIoU=best[0], bestShift=[best[1], best[2]],
                         referenceFill=int(rf.sum()), actualFill=int(af.sum()),
                         referenceBlack=int(rb.sum()), actualBlack=int(ab.sum())))
    return dict(path=str(path), reference=describe_reference(reference_path),
                background=list(COMPARISON_BACKGROUND),
                metricScope="阈值像素数量与原位掩码重合度；平移后指标只用于诊断，均非整体视觉还原率",
                meanFillError=float(np.mean([abs(r["fillRatio"]-1) for r in rows])),
                meanBlackError=float(np.mean([abs(r["blackRatio"]-1) for r in rows])), rows=rows)


def comparison(paths, output, reference_path=None):
    reference = load_reference(reference_path)
    samples = [("Reference PNG", prepare_comparison(reference, reference)[0])]
    samples.extend((Path(p).stem, prepare_comparison(reference, p)[1]) for p in paths)
    # 原位标题的固定裁剪与整数倍放大，禁止为匹配原稿拉伸或逐字对齐。
    result = Image.new("RGB", (900, len(samples) * 165), (31, 31, 31))
    draw = ImageDraw.Draw(result)
    for i, (label, image) in enumerate(samples):
        draw.text((10, i * 165 + 5), label, fill="white")
        crop = image.crop((320, 90, 765, 155)).resize((890, 130), Image.Resampling.NEAREST)
        result.paste(crop, (5, i * 165 + 28))
    result.save(output)


def read_alpha(parent, sample, canvas):
    path = (parent / sample["png"]).resolve(strict=True)
    if path.parent != parent or path.suffix.lower() != ".png" or digest(path) != sample["pngSha256"]:
        raise ValueError(f"取样图片路径或哈希无效：{path}")
    with Image.open(path) as image:
        if image.size != canvas or "A" not in image.getbands():
            raise ValueError("样本必须是原分辨率、带 Alpha 的 PNG；不自动缩放或补白")
        return np.asarray(image.getchannel("A"), dtype=np.uint8)


def bounds(mask):
    ys, xs = np.nonzero(mask)
    return [int(xs.min()), int(ys.min()), int(xs.max()) + 1, int(ys.max()) + 1] if xs.size else None


def boundary_p95(reference, actual):
    # 双向边缘距离；覆盖相同但轮廓、字腔或坐标不同，不能靠面积一项掩盖。
    a = reference & ~binary_erosion(reference)
    b = actual & ~binary_erosion(actual)
    if not a.any() or not b.any():
        return None
    return float(np.percentile(np.concatenate([distance_transform_edt(~a)[b], distance_transform_edt(~b)[a]]), 95))


def coverage_metrics(reference, actual):
    r, a = reference >= 128, actual >= 128
    return dict(referenceArea=float(reference.sum()) / 255, actualArea=float(actual.sum()) / 255,
                alphaL1=float(np.abs(reference.astype(np.int16) - actual).sum()) / 255,
                iouAt50=iou(r, a) if (r | a).any() else None,
                boundaryDistancePxP95=boundary_p95(r, a), referenceBounds=bounds(r), actualBounds=bounds(a))


def stroke_metrics(face_reference, effects_reference, face_actual, effects_actual):
    rf, re, af, ae = (alpha >= 128 for alpha in (face_reference, effects_reference, face_actual, effects_actual))
    r, a = re & ~rf, ae & ~af
    # 对齐均为原位；居中描边覆盖字面时，这里只报告可见的外扩，不推断内侧宽度。
    def outward_p95(ring, face):
        return float(np.percentile(distance_transform_edt(~face)[ring], 95)) if ring.any() and face.any() else None
    return dict(referenceOuterPixels=int(r.sum()), actualOuterPixels=int(a.sum()),
                referenceOuterPxP95=outward_p95(r, rf), actualOuterPxP95=outward_p95(a, af),
                outerIoUAt50=iou(r, a) if (r | a).any() else None,
                effectsBoundaryPxP95=boundary_p95(re, ae))


def line_regions(face, baselines, font_size):
    height = face.shape[0]
    # 在每行基线下保留下降部。若相邻行墨迹穿过分带线，不能从合并 Alpha 推断逐行宽。
    cuts = [int(round(y + font_size * .25)) for y in baselines[:-1]]
    if any(not 0 < cut < height or (face[cut-1:cut+1] >= 128).any() for cut in cuts):
        return None
    if cuts != sorted(set(cuts)):
        return None
    bands = list(zip([0] + cuts, cuts + [height]))
    return [bounds(face[top:bottom] >= 128) for top, bottom in bands]


def line_metrics(report, reference, actual):
    text = report["sourceText"].split("\n")
    sr, ta = report["sourceBaselines"], report["face"]["baselines"]
    # TMP 可以不为实际末尾空行生成字形行；只对有可见内容的行判定几何门槛。
    visible = [i for i, line in enumerate(text) if line.strip()]
    if not visible or len(sr) != len(text) or len(ta) <= visible[-1]:
        return dict(status="unverified", reason="缺少对应的逐行基线", lines=[])
    if len(ta) > len(sr):
        return dict(status="outside_target", reason="TMP 产生了额外的可排版行", lines=[])
    rs = line_regions(reference, sr, report["sourceFontSize"])
    ts = line_regions(actual, ta, report["fontSize"])
    if rs is None or ts is None:
        return dict(status="unverified", reason="像素分行不可靠：相邻行墨迹重叠或超出画布", lines=[])
    rows = []
    for index in visible:
        r, t = rs[index], ts[index]
        if r is None or t is None:
            return dict(status="unverified", reason=f"第 {index+1} 行缺少可测字面", lines=rows)
        rw, aw = r[2] - r[0], t[2] - t[0]
        dy, dw = ta[index] - sr[index], aw - rw
        allowed_w = max(2, rw * .01)
        rows.append(dict(line=index + 1, referenceBaseline=sr[index], actualBaseline=ta[index],
                         baselineErrorPx=dy, referenceInkWidth=rw, actualInkWidth=aw, inkWidthErrorPx=dw,
                         allowedInkWidthErrorPx=allowed_w, withinTarget=abs(dy) <= 1 and abs(dw) <= allowed_w))
    return dict(status="within_target" if all(row["withinTarget"] for row in rows) else "outside_target", lines=rows,
                baselineScope="PSD 文本元数据基线，对比 TMP 实际基线；行宽为 PNG 50% Alpha 墨迹包围宽度")


@lru_cache(maxsize=32)
def font_postscript_name(path, expected_hash):
    if not path or not expected_hash:
        return None
    try:
        from fontTools.ttLib import TTFont
        if digest(Path(path)) != expected_hash:
            return None
        with TTFont(path) as font:
            return font["name"].getDebugName(6)
    except (ImportError, OSError, KeyError, ValueError):
        return None


def compare_layer(photoshop_manifest, tmp_manifest):
    ps_path, tmp_path = map(calibration_path, (photoshop_manifest, tmp_manifest))
    ps, tmp = (json.loads(path.read_text(encoding="utf-8-sig")) for path in (ps_path, tmp_path))
    if ps["sourceSha256"] != tmp["sourceSha256"] or ps["sourceMetaSha256"] != tmp["sourceMetaSha256"]:
        raise ValueError("Photoshop 和 TMP 取样不是同一份 PSD/导入配置")
    layer = ps["layers"][str(tmp["layerId"])]
    for mode in ("face", "effects"):
        if layer[mode]["layerId"] != tmp["layerId"] or layer[mode]["mode"] != mode or tmp[mode]["mode"] != mode:
            raise ValueError("取样图层或字面/效果身份不匹配")
    canvas = (tmp["width"], tmp["height"])
    reference, effects_reference = (read_alpha(ps_path.parent, layer[m], canvas) for m in ("face", "effects"))
    actual, effects_actual = (read_alpha(tmp_path.parent, tmp[m], canvas) for m in ("face", "effects"))
    if not all((alpha >= 128).any() for alpha in (reference, effects_reference, actual, effects_actual)):
        raise ValueError("样本没有可比较的字面/效果覆盖；检查目标、颜色或透明度")
    flags = []
    if any(layer[mode]["text"] != tmp["sourceText"] for mode in ("face", "effects")):
        flags.append("Photoshop 实际文字与磁盘文本元数据不一致")
    if not all(layer[mode]["fontsVerified"] for mode in ("face", "effects")):
        flags.append("Photoshop 未确认全部源字形字体")
    resolved_font = font_postscript_name(tmp["fontPath"], tmp["fontSha256"])
    if not resolved_font or set(tmp["sourceFonts"]) != {resolved_font}:
        flags.append("TMP 有字体替代，或无法确认原字体")
    if tmp["tmpText"] != tmp["sourceText"]:
        flags.append("TMP 与 PSD 文案不同，可能发生字符替换")
    return dict(layerId=tmp["layerId"], node=tmp["node"], variant=tmp["variant"], adjustment=tmp["adjustment"],
                source=tmp["source"], prefab=tmp["prefab"], font=resolved_font, shader=tmp["shader"], canvas=list(canvas),
                sourceSha256=tmp["sourceSha256"], sourceMetaSha256=tmp["sourceMetaSha256"], prefabSha256=tmp["prefabSha256"],
                parameters=dict(weight=tmp["weight"], characterSpacing=tmp["characterSpacing"], lineSpacing=tmp["lineSpacing"]),
                eligibility="unverified" if flags else "comparable", reasons=flags,
                layout=line_metrics(tmp, reference, actual), face=coverage_metrics(reference, actual),
                effects=coverage_metrics(effects_reference, effects_actual),
                stroke=dict(sourcePosition=tmp["strokePosition"], sourceWidthPx=tmp["strokePixels"],
                            **stroke_metrics(reference, effects_reference, actual, effects_actual)),
                scope="1× 原坐标、Alpha 轮廓；不比色、不把局部指标当作整体还原率")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("paths", nargs="+")
    parser.add_argument("--report")
    parser.add_argument("--comparison")
    parser.add_argument("--reference", help="显式指定参考 PNG；默认 Photoshop 原生导出，不执行去白底")
    parser.add_argument("--photoshop-manifest", help="按图层成对取样的 photoshop.json；位置参数改为 Unity 取样 JSON")
    parser.add_argument("--check-title-stroke", action="store_true", help="只检查 Hell 黑像素数量回归，不判定视觉还原度")
    args = parser.parse_args()
    if args.photoshop_manifest:
        if args.reference or args.comparison or args.check_title_stroke:
            parser.error("逐图层清单模式不能与历史固定样本选项混用")
        reports = [compare_layer(args.photoshop_manifest, path) for path in args.paths]
        result = json.dumps(reports, ensure_ascii=False, indent=2, allow_nan=False)
        if args.report:
            with calibration_path(args.report).open("x", encoding="utf-8") as file:
                file.write(result)
        print(result)
        return
    reports = [compare(path, args.reference) for path in args.paths]
    if args.report:
        Path(args.report).write_text(json.dumps(reports, ensure_ascii=False, indent=2), encoding="utf-8")
    if args.comparison:
        comparison(args.paths, args.comparison, args.reference)
    print(json.dumps([dict(path=r["path"], reference=r["reference"], metricScope=r["metricScope"],
                           fillError=r["meanFillError"], blackError=r["meanBlackError"],
                           titles=[x for x in r["rows"] if x["id"] in (1057, 1058)]) for r in reports], ensure_ascii=False))
    if args.check_title_stroke:
        for report in reports:
            hell = next(r for r in report["rows"] if r["id"] == 1058)
            assert abs(hell["blackRatio"]-1) <= 0.10, "Hell 黑色阈值像素数量与参考相差超过 10%；仅数量回归，不是视觉还原度判定"


if __name__ == "__main__":
    main()
