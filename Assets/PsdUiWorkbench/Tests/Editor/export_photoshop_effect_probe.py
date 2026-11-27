"""从磁盘 PSD 的隔离副本采集同坐标的 Photoshop 字面及完整效果。"""
import argparse
import hashlib
import json
import shutil
import tempfile
from pathlib import Path
from urllib.parse import unquote


def calibration_path(path):
    # 不把诊断产物放进 Assets，避免 Unity 导入、配置写回或覆盖历史证据。
    root = (Path(tempfile.gettempdir()) / "PsdUiWorkbenchTextCalibration").resolve()
    result = Path(path).resolve()
    if result == root or not result.is_relative_to(root):
        raise ValueError(f"诊断路径必须在 {root} 的子目录内")
    return result


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


SCRIPT = r'''(function () {
    var original = app.documents.length ? app.activeDocument : null;
    var source = null, work = null, dialogs = app.displayDialogs, results = [];
    function find(container, id) {
        for (var i = 0; i < container.layers.length; i++) {
            var layer = container.layers[i];
            if (layer.id == id) return layer;
            if (layer.typename == "LayerSet") { var nested = find(layer, id); if (nested) return nested; }
        }
        return null;
    }
    function isolate(container, keep) {
        for (var i = 0; i < container.layers.length; i++) {
            var layer = container.layers[i]; layer.visible = keep["id" + layer.id] === true;
            if (layer.typename == "LayerSet") isolate(layer, keep);
        }
    }
    function descriptor(layer) {
        var ref = new ActionReference(); ref.putIdentifier(charIDToTypeID("Lyr "), layer.id);
        return executeActionGet(ref);
    }
    function hasActiveEffects(layer) {
        var info = descriptor(layer), visible = stringIDToTypeID("layerFXVisible");
        var key = stringIDToTypeID("layerEffects"), enabled = stringIDToTypeID("enabled");
        if (!info.hasKey(key) || (info.hasKey(visible) && !info.getBoolean(visible))) return false;
        var fx = info.getObjectValue(key);
        function isActive(item) { return item.hasKey(enabled) && item.getBoolean(enabled); }
        for (var i = 0; i < fx.count; i++) {
            var id = fx.getKey(i), kind = fx.getType(id);
            if (kind == DescValueType.OBJECTTYPE && isActive(fx.getObjectValue(id))) return true;
            if (kind == DescValueType.LISTTYPE) {
                var list = fx.getList(id);
                for (var j = 0; j < list.count; j++)
                    if (list.getType(j) == DescValueType.OBJECTTYPE && isActive(list.getObjectValue(j))) return true;
            }
        }
        return false;
    }
    function verifyFonts(layer) {
        var text = stringIDToTypeID("textKey"), styles = stringIDToTypeID("textStyleRange");
        var style = stringIDToTypeID("textStyle"), available = stringIDToTypeID("fontAvailable");
        var info = descriptor(layer).getObjectValue(text);
        if (!info.hasKey(styles)) return false;
        var ranges = info.getList(styles);
        for (var j = 0; j < ranges.count; j++) {
            var item = ranges.getObjectValue(j).getObjectValue(style);
            if (!item.hasKey(available) || !item.getBoolean(available)) return false;
        }
        return ranges.count > 0;
    }
    try {
        app.displayDialogs = DialogModes.NO;
        source = app.open(new File(COPY_PATH));
        var jobs = JOBS;
        for (var i = 0; i < jobs.length; i++) {
            work = source.duplicate("Workbench 文字还原原稿取样", false);
            var job = jobs[i], layer = find(work, job.id);
            if (!layer || layer.kind != LayerKind.TEXT) throw new Error("源图层不是文字：" + job.id);
            var keep = {}, chain = [], current = layer;
            while (current.typename != "Document") {
                keep["id" + current.id] = true; chain.push(current); current = current.parent;
            }
            isolate(work, keep);
            var item = layer.textItem;
            var text = item.contents, font = item.font, size = item.size.as("pt"), tracking = item.tracking;
            var x = item.position[0].as("px"), y = item.position[1].as("px"), bold = item.fauxBold;
            var fontsVerified = verifyFonts(layer);
            if (job.mode == "face") {
                for (var j = 0; j < chain.length; j++) {
                    if (!hasActiveEffects(chain[j])) continue;
                    work.activeLayer = chain[j];
                    executeAction(stringIDToTypeID("disableLayerFX"), undefined, DialogModes.NO);
                    if (hasActiveEffects(chain[j])) throw new Error("未能隔离真实图层效果：" + chain[j].id);
                }
            }
            work.activeLayer = layer;
            if (text != item.contents || font != item.font || size != item.size.as("pt") || tracking != item.tracking ||
                x != item.position[0].as("px") || y != item.position[1].as("px") || bold != item.fauxBold)
                throw new Error("隔离效果意外改变文本属性：" + job.id);
            // 不改文字、不换字体、不重排。PNG 在独立副本写出。
            work.saveAs(new File(job.output), new PNGSaveOptions(), true, Extension.LOWERCASE);
            var fields = [layer.id, layer.name, text, font, size, tracking, bold, x, y, item.antiAliasMethod,
                fontsVerified && verifyFonts(layer)];
            for (var k = 0; k < fields.length; k++) fields[k] = encodeURIComponent(String(fields[k]));
            results.push(fields.join("\t"));
            work.close(SaveOptions.DONOTSAVECHANGES); work = null;
        }
        return results.join("\n");
    } finally {
        try { if (work) work.close(SaveOptions.DONOTSAVECHANGES); }
        finally {
            try { if (source) source.close(SaveOptions.DONOTSAVECHANGES); }
            finally { app.displayDialogs = dialogs; if (original) app.activeDocument = original; }
        }
    }
})();'''


def run(source, output_dir, ids):
    import win32com.client

    source = Path(source).resolve(strict=True)
    folder = calibration_path(output_dir)
    if source.suffix.lower() not in {".psd", ".psb"} or not source.is_file():
        raise ValueError("需要磁盘上的 PSD 或 PSB")
    if not ids or any(layer_id <= 0 for layer_id in ids) or len(ids) != len(set(ids)):
        raise ValueError("需要不重复的正数图层 ID")
    app = win32com.client.GetActiveObject("Photoshop.Application")
    state = "app.documents.length ? [app.documents.length,app.activeDocument.id,app.activeDocument.saved].join('|') : '0'"
    before = app.DoJavaScript(state)
    meta = Path(str(source) + ".meta")
    source_hash, meta_hash = digest(source), digest(meta) if meta.exists() else None
    folder.mkdir(parents=True, exist_ok=False)
    try:
        with tempfile.TemporaryDirectory(prefix="取样-", dir=folder) as temp:
            scratch = Path(temp)
            copied = scratch / ("source" + source.suffix.lower())
            shutil.copyfile(source, copied)
            if digest(copied) != source_hash:
                raise ValueError("磁盘副本哈希不匹配")
            jobs = [dict(id=id_, mode=mode, output=(scratch / f"{id_}-{mode}.png").as_posix())
                    for id_ in ids for mode in ("face", "effects")]
            script = SCRIPT.replace("COPY_PATH", json.dumps(copied.as_posix())).replace("JOBS", json.dumps(jobs))
            rows = app.DoJavaScript(script).split("\n")
            if len(rows) != len(jobs):
                raise ValueError("Photoshop 返回的图层数不等于取样任务数")
            reports = {}
            for job, row in zip(jobs, rows):
                values = [unquote(v) for v in row.split("\t")]
                if len(values) != 11 or int(values[0]) != job["id"]:
                    raise ValueError("Photoshop 图层取样身份不匹配")
                png = Path(job["output"])
                report = dict(layerId=job["id"], mode=job["mode"], name=values[1],
                              text=values[2].replace("\r\n", "\n").replace("\r", "\n"), font=values[3],
                              fontSize=float(values[4]), tracking=float(values[5]), fauxBold=values[6] == "true",
                              origin=[float(values[7]), float(values[8])], antiAlias=values[9],
                              fontsVerified=values[10] == "true", png=png.name, pngSha256=digest(png))
                reports.setdefault(job["id"], {})[job["mode"]] = report
            for job in jobs:
                png = Path(job["output"])
                shutil.move(png, folder / png.name)
        result = dict(source=str(source), sourceSha256=source_hash, sourceMetaSha256=meta_hash,
                      photoshopVersion=app.Version, layers=reports)
    finally:
        after = app.DoJavaScript(state)
        if before != after or digest(source) != source_hash or (digest(meta) if meta.exists() else None) != meta_hash:
            raise RuntimeError("正式 PSD、meta 或 Photoshop 文档现场发生变化，当前证据不可用")
    manifest = folder / "photoshop.json"
    with manifest.open("x", encoding="utf-8") as file:
        json.dump(result, file, ensure_ascii=False, indent=2)
    return manifest


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", required=True, help="磁盘上的 PSD/PSB")
    parser.add_argument("--output-dir", required=True, help="校准临时目录下尚未使用的子目录")
    parser.add_argument("ids", nargs="+", type=int)
    args = parser.parse_args()
    print(run(args.source, args.output_dir, args.ids))
