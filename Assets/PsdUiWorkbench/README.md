# PSD UI Workbench

工作台把 PSD/PSB 的已应用导入结果和用户确认的设置转成视觉资源。新建视觉 Prefab、审核已有 Prefab 见[导出 UGUI Prefab](#导出-ugui-prefab)；独立 PNG 与直接引用 PSD Sprite 的区别见[正式 TMP 导出](#正式-tmp-导出)。游戏交互和运行时开窗不在这里实现。

支持 Unity 6000.3.20f1 / 2D PSD Importer 12.0.2，入口：`Tools/PSD UI Workbench`。

## 分层

四个工作台程序集均限 Editor。按要改变的行为选代码落点，而不是按导出文件最终存放的位置选：

| 工作区 | 负责什么 |
| --- | --- |
| [Core](Editor/Core/) | [PsdSession](Editor/Core/Application/PsdSession.cs) 管理当前文档的选择、显隐、导出排除和命名等状态；[PsdPrefabPlanner](Editor/Core/Application/PsdPrefabPlanner.cs) 从快照计算节点、坐标和绘制顺序。这里不引用 Unity，持久化通过仓储接口完成。 |
| [Infrastructure](Editor/Infrastructure/) | 读取 Importer 数据，处理图片、字体和配置持久化，实际写入 Prefab 或应用审核后的资产修改。外部库以[程序集声明](Editor/Infrastructure/PsdUiWorkbench.Infrastructure.asmdef)为准。 |
| [AiNaming](Editor/AiNaming/) | 生成并展示命名建议；用户应用后才通过会话保存，AI 响应不是节点名称的真值。 |
| [Presentation](Editor/Presentation/) | 工作台窗口、图层树、预览、图片与 Prefab 差异审核界面；收集选择、展示草稿、调用相应的规划或写入入口。 |

**审核已有 Prefab 的视觉差异**属于工作台；**给视觉 Prefab 挂窗口脚本**属于[独立 Editor 桥接](../EditorIntegrations/PsdWorkbenchAutoBind/Editor/PsdScriptOnlyAttachPipeline.cs)。桥接引用两端，并向工作台提供 AutoBind 的命名前缀；两端的程序集不互相引用。`Btn_` 一类名称不会让视觉导出自动添加对应的交互组件。

## 使用

选择或拖入项目内 PSD/PSB。左侧为独立图层树，右侧画布按原始 PSD 位置显示**已应用的导入结果**。滚轮缩放，中键或右键平移，“适应窗口”恢复全图。

“打开官方 Inspector”调用公共接口 `EditorUtility.OpenPropertyEditor`，打开当前 PSD 主资源的独立属性窗口。Importer 选择、Settings、Layer Management 和 Apply/Revert 都由 Unity 官方窗口管理，工作台不持有官方 Editor，也不拦截其待应用设置。官方 Apply 后，工作台收到资源通知，刷新快照并重新叠加自己的显隐配置。

左侧 `Layers` 的「预览显示」勾选跟随节点缩进，只控制 Workbench 的画布预览。PSD 图层显隐和 Prefab 的 `activeSelf` 各自独立；是否导出另行设置。画布和分组的勾选表示自身开关，不汇总后代状态。关闭父级会保留子级勾选，关闭期间仍可修改子级；受父级隐藏时仅名称和图标置灰。缺少独立 Sprite 的节点禁用勾选；合并组作为一张 Sprite 控制，内部层不能独立显示。

勾选不改变当前选择。隐藏节点保留树选择，隐藏选框并退出画布命中；恢复显示后恢复选框。组边界取当前可见的导入后代并集。“重置显示”恢复全部开关，同时清除已经删除图层的残留配置。

## 配置与生命周期

显隐和导出排除配置保存在 `Assets/PsdUiWorkbench/Configs/<PSD_GUID>.asset`，以稳定图层 ID 记录，不写回源 PSD。首次读取不创建配置；首次修改才创建。配置支持 Undo/Redo；连续修改合并到约 0.3 秒后的保存，窗口关闭或脚本重载时立即写入待保存配置。Undo 首次修改会留下默认配置资产，便于 Redo。

新图层默认显示；删除图层的 ID 保留但不生效，重置时清除。PSD 重命名、移动和重导入均按 GUID + 图层 ID 恢复。选择与最近资源另存编辑器 SessionState，按项目路径和资源 GUID 隔离，在同一次 Editor 会话内重开窗口及脚本重载后恢复，不写入共享显隐配置。

加载、导入或数据失效时才重建快照和 Image。显隐操作不写 PSD、PSD `.meta`、Importer Override 或官方设置，不触发 PSD 重导入，不复制纹理、不读 CPU 像素、不修改 Read/Write。

## 限制与验证

画布预览使用已导入的 Sprite（包括文字的预览图），按最上层矩形命中，不检查透明像素，也不保证还原 Photoshop 全部效果。这是预览限制，不是导出限制：独立 PNG、九宫格、图片复用和可编辑 TMP 有各自的导出流程。

工作台已有用例见 [Tests/Editor/](Tests/Editor/)，跨框架挂载见[桥接用例](../EditorIntegrations/PsdWorkbenchAutoBind/Tests/Editor/)。[VALIDATION.md](VALIDATION.md) 和归档的字形实验记录对应当时的输入与版本，不代表当前验收。

## 源图层类型识别与保留设置切换

类型扩展针对 Unity 6000.3.20f1 / 官方包 12.0.2。请先在 Project 中选择使用官方 PSDImporter 的 PSD/PSB，再运行：

- `Assets/PSD UI Workbench/保留设置切换到 Workbench Importer`
- 返回原版时使用 `Assets/PSD UI Workbench/保留设置切换到官方 PSDImporter`

**已有资源不要直接在 Inspector 下拉框切换 Importer 类型。** 实测 Unity 会重建托管导入设置并生成新的 Sprite ID；专用命令保存官方序列化字段、切换、恢复并重导入，再校验设置、Sprite ID/local file ID 和主资源类型，失败时尝试回退。未 Apply 的 Inspector 修改会阻止专用切换。该命令显式改变 Importer，会执行两次导入；普通预览和显隐不会导入。命令仅处理单个选中资源，不提供 Undo，不自动迁移项目资源。

菜单依赖 12.0.2 的官方序列化字段适配，版本升级必须复验。官方 Inspector 仍承担 Settings、Layer Management、Apply/Revert；派生类只用薄桥接 Editor 注册，不重写布局。

Core 的 `PsdNode.SourceKind` 表达 `Unknown / Group / Text / NonText`。Infrastructure 的独立 `PsdLayerMetadataReader.Read(Stream)` 只读取 8 位 PSD/PSB 图层记录，识别 lyid、lsct/lsdk、TySh/tySh；跳过像素。派生 Importer 调用官方导入后，检查本次主资源和纹理，再将结果保存为固定标识 `workbench.layerTypes` 的 Editor 子资源。它不额外创建配置文件，也不在导入回调中调用 AssetDatabase 导入或保存方法。

工作台仅消费导入缓存：文本显示 T，非文本显示图像符号，未知显示 ?，分组保留文件夹图标。NonText 不进一步区分形状、智能对象、调整层；预览仍使用官方 Sprite；派生 Importer 另缓存源文字与样式，供正式 TMP 导出使用。16/32 位、类型读取失败或源 ID 缺失/重复时显示未知和诊断，保留官方导入产物。原版 PSDImporter 保持原预览，非分组类型为未知；窗口不会额外扫描 PSD。

新增类型与显隐配置独立：未导入和合并子层可以识别源类型，但不因此获得独立 Sprite。最新验证见 `Documentation/layer-types-tests.json` 和 VALIDATION.md 的类型识别记录。

## 导出 UGUI Prefab

点击工具栏「导出 UGUI Prefab」。没有可用主 Prefab 或同名目标时新建；否则核对已有目标。若输入、导出产物和可审核内容均未变，工具栏导出按钮旁显示「无改动，未写入」，不弹审核；从图片审核提交触发时，图片窗口也会显示结果。不能确认无改动时打开「差异审核」；未关联的目标须先确认配对，查看差异不写资产。要生成独立版本，请选「另存为副本」，不会覆盖资产或改变审核关联。

「差异审核」显示 Workbench 与当前 Prefab 两棵树。默认「按导出对齐」；只有经历史记录核实的旧包装才补出 `Content` 或合并显示 TMP 包装。「真实层级」用于对照 PSD 和 Prefab 各自的父子关系。点击行内应用按钮，**对面直接显示带「未保存」标记的预览**；只有该列下方的确认按钮会写入。筛选不清空待应用内容；两列按稳定身份联动，不按名称猜配对。预览只展示层级和字段，不是最终画面。

如果旧审核记录与当前 Prefab 完全对不上，窗口保留两棵真实树，只提示「修复配对」，不会把对象编号变化当作节点增删。旧编号和路径可在「对象编号诊断」查看。核对候选路径并逐项确认，歧义项可以在右树手选；只保存勾选项并重置这些项的字段基线，不改 Prefab 或主关联。只有确认是正式新建且已重读核实的产物、且同 GUID 旧版本没有任何仍有效的对象记录，才登记新的导出基线。

正式新导出的根节点自带 Screen Space - Overlay Canvas、CanvasScaler、GraphicRaycaster。顶层图层直接挂到根节点，不自动生成 `Content`；有效图层中真实存在的 `Content` 分组照常导出。CanvasScaler 参考分辨率等于源画布，Match Width Or Height=0.5，参考 PPU=100。布局保留以画布中心为基准的局部坐标。旧 Prefab 不会被自动拆层；历史候选入口保留原结构。

导出计划保留允许导出的图层和必要分组；普通图片使用 Image，受支持的文本生成 TMP，不受支持的文本跳过并报告，不回退为 Image。新建、重新生成和另存副本时，工具新建的普通节点和画布容器默认激活，不继承预览勾选或 PSD 图层的显隐值。未导入或已合并且没有独立 Sprite 的子层跳过。导出不包含官方 Inspector 待 Apply 的设置。

`PsdPrefabPlanner.Build` 根据文档快照、生成时的激活规则、导出排除、命名及复用设置计算计划。窗口决定新建还是进入差异审核；资源解析、Preview Scene 构建、保存与清理属于 Infrastructure。

Preview Scene 没有屏幕尺寸，提前激活 Canvas 可能导致 Unity 将受驱动根矩形保存为零缩放。工具在 inactive 根下构建，保存后再写入根最终激活状态。临时对象和 Preview Scene 在成功或失败时都释放。

直接引用 PSD Sprite 的路径不写 PNG，导出的图片仍依赖源资源和稳定 Sprite ID；需要独立图片时选 PNG 路径。两者都不会自动切换 Importer 或回写源 PSD。正式 TMP 路径另需已应用的文本缓存；以后勾选图层不会自动覆盖已导出的 Prefab。

- **右 → 左「应用到 Workbench」**：安全单解直接预览；只有需要决策时才显示结构选项，选择后实时更新左树。确认只写当前 PSD 的 Workbench 结构配置，支持 Unity 撤销。受支持的根下零偏移全拉伸容器只作为逻辑分组，不复制锚点；成员须稳定配对、完整保留必要的源分组，不改变画布位置、显隐或绘制顺序。
- **左 → 右「应用到现有 Prefab」**：可预览名称和可安全验证的同父级位置。三边的显隐值不比较、不计入差异，也不提交到已有 Prefab；如果导入后实际缺少节点或 Sprite，仍会提示。尚未配对的普通 PSD 分组，也可预览把同一安全父级下连续且有稳定配对的原节点归入新分组。确认后只新增空 `RectTransform` 分组，不重建成员；保留原对象、组件的 fileID、引用、激活状态和绘制顺序，通过重读才保存相应配对和基线。歧义、布局驱动和不受支持的嵌套结构不会自动改动。
- 两列都有预览时，先确认或取消左列；重读后只保留仍有效的右列决定。右列有分组和字段时先确认分组，字段需另行确认；原有写入边界不放宽。

结构接收不导入新图层、删除对象、复制组件或覆盖坐标，不接收布局驱动和嵌套实例。未配对和未解决的独立差异仍保留。若源 PSD 后续改变层级，旧结构会停用，工作台可通过「重做结构审核…」清除过期决定后重新比较；没有自动回写 PSD。PSD 重新导入即可在 Workbench 看到更新；需要重建 PNG 或 TMP 资源时再使用导出。

## TMP 外描边验证

以下是早期实验记录；当前材质选择见[按 PSD 选择描边](#按-psd-选择描边)。

2026-11-16 已完成 13 个 TOXIA 文本层的字面/真实外描边联合对照。首 H 在开关正式描边时字面逐像素不变；横向扩张的左右分配会影响不同字符。对称候选在本组 13 层的字面及外轮廓诊断量均改善，但仍需处理 Canvas 缩放后才能接入生产。详见 [字面与外描边联合验证](Documentation/TMP_OUTLINE_BOLD_VERIFICATION.md)，正式默认未改。

2026-11-16 无描边验证：关闭模拟粗体后的 TOXIA 48 字号首 H 已较接近 Photoshop；恢复源 Tracking 后，两个 Normal 样本的排版改善。原 PSD 的 `fauxBold=true` 字面仍有差异，间距不能修复单字增粗。下一步优先校准 Character／Word，补充 Line／Paragraph，Horizontal Scale 保持 1。方向性增粗仅保留为实验，正式参数未改。见 [字面、字重与间距诊断](Documentation/TMP_FILL_DIAGNOSIS.md) 和 [原位对照](Documentation/PsdTextAudit/StrokeDiagnosis/fill-spacing-review.png)。视觉基准采用 [Photoshop 原生 PNG](Documentation/PSD_REFERENCE_CORRECTION.md)，不将 IoU 当作还原率，也未宣称基本完全一致。

标准 Outline＋Face Dilate 的独立实验、跨字体公式、阴影联动与适用范围见 [TMP_OUTLINE_VALIDATION.md](Documentation/TMP_OUTLINE_VALIDATION.md)。已完成三个字体、两个标准 Shader 的 864 组矩阵与缩放/字重探针；细描边混色、邻字遮挡和距离场范围均有明确限制。该段记录早期独立实验；正式接入状态见下方“正式 TMP 导出”。

追加的 15 个字体文件／字面、3024 组矩阵与 SDF16、Sharpness 联合验证见 [扩展验证](Documentation/TMP_OUTLINE_EXTENDED_VALIDATION.md)。本轮确认公式无需按字体名称分别调系数，但 1 px 小字号细笔画仍有明显混色；Sharpness 会改变原始填充外观，不能作为默认无损修复。

## 实际 PSD 文本审计与占位验证

[战斗 PSD 文本审计](Documentation/PSD_TEXT_AUDIT.md) 已读取全部 20 层文字、样式段、变换和启用的效果。13 层 TOXIA 完成实际填充对照；另外 7 个缺字体段按已确认规则使用项目默认 TMP 字体、固定 36 UI 单位、普通字重、无描边/阴影，混排中的已有字体段继续正常处理。占位不参与原稿严格匹配统计。

该阶段的离线 JSON 继续仅用于 Tests/Editor 审计；正式导出已经改为消费 C# Importer 缓存。官方 Sprite 不含 Photoshop 图层效果，因此当前填充对照不能代替原稿描边验收。

## 可编辑 TMP 候选

已生成可在 Unity 中直接打开的 [TMP 候选 Prefab](<Exports/战斗主菜单 TMP候选 1/战斗-主菜单界面_TMP候选.prefab>)：19 个文本图层、27 个 TMP 组件、32 个 Image，其中 6 个缺字体段使用固定占位。新增独立 Core 文本模型/布局规划和 Infrastructure TMP 构建/保存模块；这是历史验证样板；当前窗口默认入口已接入正式文本缓存。

[候选说明、整图渲染及验收](Documentation/TMP_CANDIDATE_PREFAB.md) 记录了原生居中修正、字体/材质持久化、显隐、失败清理和当前限制。该样板仍使用离线审计入口，不是任意 PSD 的正式文本导出功能；每次生成创建唯一目录，不覆盖已有编辑。

## 正式 TMP 导出

新建或另存为副本时，选择「独立 PNG（正式导出）」或「直接引用 PSD Sprite（快速调试）」。前者先打开图片审核；后者不生成 PNG、Prefab 仍依赖源 PSD。两条路径使用相同的文本渲染规则。普通导出在图片审核里改过目标目录后，会在保存设置前重新检查；若转到 Prefab 差异审核，不保存这次图片设置，也不生成资源。

按钮旁的「生成并挂载窗口脚本」默认关闭，两条 Prefab 路径共用。开启后确认名称和路径，导出成功才生成并挂载 `View` 与 AutoBind；正式组件绑定仍在 Inspector 完成。同名产物不覆盖，挂载失败保留视觉 Prefab。「仅导出 PNG」不受勾选影响；已有 Prefab 可从 `Tools → UI → 接入已有Prefab` 接入。

在图片审核窗口打开「导出设置」，可修改「Prefab 根目录」并预览预计路径。默认在 `Assets/AAGame/Prefabs/Views/<根节点名>/` 保存主 Prefab 及本次生成的子 Prefab；PNG 与直接引用 PSD Sprite 两路共用。应用只更新草稿，保存后才生效。生成的 TMP 字库和独立材质分别平铺到 `Assets/AAGame/UI/Fonts/Generated/`、`Assets/AAGame/UI/Materials/Generated/`，不按界面分目录、不跨界面自动合并。不迁移旧资产。

派生 Importer 在官方导入成功后保存 `workbench.text` 子资源，导出消费缓存而不重新解析 PSD。v4 缓存仍可导出原先支持的外描边；如旧缓存曾拒绝居中描边，请重新导入该 PSD，生成包含描边位置的 v5 缓存。使用原版 Importer 或缺失文本缓存时，正式 TMP 导出会提示处理，不会把未识别文字转成图片。

字体按项目 TTF/OTF 的 PostScript name 匹配，不扫描系统字体。同层有多个字体时选可覆盖整层文本的已有映射；无法建立文本的图层会跳过并报告原因。当前仅支持已验证范围内的 8 位、72 DPI、水平单行点文本及正常混合的单色外描边或居中描边；不支持的效果以图层名和 ID 报告。

[早期 TMP Prefab](<Exports/战斗-主菜单界面_TMP校正 1.prefab>) 和[正式接入记录](Documentation/TMP_EXPORT.md) 仅供历史对照。符合布局兼容校验的普通单 TMP 图层（包括纯 TMP 绑定前缀）在新导出中直接挂 `TextMeshProUGUI`，不额外套父节点；图层矩形、字距、基线和显隐不因此改变。混合前缀或无法等价合并的排版保留兼容包装。已存在的 Prefab 不自动拆包。

单行水平点文本的 Photoshop 弧形（`warpArc`，±30% 内、无透视）在新导出中仍保留一个可编辑 TMP。弯曲在文字网格重建时近似应用，可保留源整体旋转，不改节点矩形、材质或字号字距。其他变形如果原文本可导出，则保留平直 TMP 并在导出结果说明；原本无法导出的文字仍跳过，不转图片。旧缓存仍按旧能力工作；如需识别弧形，请单独重新导入该 PSD。已有 Prefab 的差异审核不会写入弧形参数。

## 按 PSD 选择描边

无描边文字使用普通 TMP 材质；PSD 外描边继续使用 `TextMeshPro/Mobile/Distance Field (Outer Outline)`，字面和描边的覆盖分开计算。居中描边使用原生 TMP SDF Shader，以字形实际缩放换算 PSD 描边总宽度，不使用 `_FaceDilate` 向外补偿。内描边暂不支持。旧「标准 TMP 模拟外描边」生产分支已移除；历史 GPU 补偿验证只留在测试程序集，不会修改既有导出资产。

历史 [精简 Prefab](<Exports/战斗-主菜单界面_单字形共享材质.prefab>) 为 27 TMP、32 Image、14 个共享文字材质，无 Workbench 运行时组件或布局纹理。早期 Shader 原理、材质复用参数与验收记录见 [说明](Documentation/TMP_OUTER_SHADER.md)。

## 邻字覆盖：静态单 Pass 原型

当前实验导出增加小额 advance 补偿，仅处理已有字体、单一样式、伪粗体文本且源宽度差异不超过 2% 的情况，源 Tracking、字号和缩放保持。[字形校验 Prefab](<Exports/战斗-主菜单界面_单Pass字形校验.prefab>) 可直接查看。

[邻字合成静态原型](<Tests/Editor/ArchivedGlyphUnion/Assets/单Pass邻字合成静态原型.prefab>) 已归档。使用 `TextMeshPro/Mobile/Distance Field - PSD Glyph Union Prototype`；早期验证证实部分样本的交界覆盖改善，但实际 PSD 中收益不明显，当前不再提供该导出模式。历史回归 63/63 的证据保留，不能视为当前方案的回归数量。

该原型尚未进入导出菜单：文字、字体或字距等排版变化后必须重新生成邻字表，不能直接用于动态计时器或数值。没有加入运行时同步脚本。额外布局查询、邻字采样与独立材质会增加成本，尚未做移动设备性能验收。详细架构、限制及截图见 [邻字合成验证](Documentation/TMP_GLYPH_UNION.md)。

## 动态邻字合成（已退役）

邻字合成的导出入口和正式接入已删除，相关代码、Shader、Prefab 与测试迁入 Editor 限定的 [历史实验目录](Tests/Editor/ArchivedGlyphUnion/README.md)。资源迁移保留 GUID；历史测试改为 Explicit，不进入普通回归。旧模式参数现在会被拒绝，不会静默生成另一种结果。

普通 TMP 自身即可运行时改字、换行和改变排版，不需要此同步器；也不再受邻字原型 32 个可见字形的限制。少数字形交界处的轻微覆盖差异被接受，整体偏胖继续从字体、伪粗体和描边参数核对，不在本轮盲目降低字重。

历史的 [事件、生命周期和验证说明](Documentation/TMP_GLYPH_UNION_RUNTIME.md) 留作调查记录。当前材质共享、资源成本与验收以 [TMP_SINGLE_GLYPH.md](Documentation/TMP_SINGLE_GLYPH.md) 为准，移动设备批次和 GPU 性能尚未实测。


## 可选字形局部补偿

历史实验曾提供“PSD 外描边＋字形局部补偿（TOXIA，可选验证）”：仅对 TOXIA 使用独立字库与局部水平伪粗体，普通字重不受影响。保留普通 TMP、字距及共享材质；[当时的 Prefab](<Exports/战斗-主菜单界面_字形局部补偿.prefab>)、[验证与实际截图](Documentation/TMP_GLYPH_SPACE_VERIFICATION.md) 仅作对照，不是当前导出菜单或通用字体规则。


可选字形局部补偿已修正 `4` 顶部斜向缺口，新导出使用三次主图集采样及少量纵向补偿；旧材质表现保留。[细笔画修正 Prefab](<Exports/战斗-主菜单界面_细笔画修正.prefab>)、[实际对照与限制](Documentation/TMP_THIN_STROKE_REPAIR.md)。仍是单 Pass 及共享材质，GPU 成本未实测。
