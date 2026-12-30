# KKS TTF Font Loader (Mono)

一个面向 **Koikatsu Sunshine / KKS（Mono）** 的 BepInEx 自定义字体替换插件。

本项目基于 [you9you/BepInEx-TTFLoaderPlugin](https://github.com/you9you/BepInEx-TTFLoaderPlugin) 的 Mono 版本进行适配与重构，直接加载游戏根目录下的 `.ttf` / `.otf` 字体，统一替换游戏中的 `UnityEngine.UI.Text` 与 TextMesh Pro（TMP）文本，免装系统字体即可全面兼容中文字体、紧凑裁剪界面以及 XUnity.AutoTranslator。

- **适用环境**：Koikatsu Sunshine（Unity 2019.4 / Mono）、BepInEx 5.x（`.NET Framework 4.7.2`）

---

## 核心特性

- **开箱即用、免装系统字体**：直接读取游戏根目录中的单字体 `.ttf` / `.TTF` 或 `.otf` / `.OTF` 文件，TMP 与 Legacy `UnityEngine.UI.Text` 均无需提前打包 AssetBundle、手动制作 TMP FontAsset 或向系统字体目录安装字体。
- **全界面覆盖**：同时支持 `UnityEngine.UI.Text` 与 `TextMesh Pro`，并通过 Harmony 监听运行时动态创建、启用与更新的文本。
- **CJK 动态 Atlas 优化**：针对中日韩大字符集配置 `4096×4096` 运行时动态 SDF Atlas，并自动将游戏原生 TMP 字体注册为逐字 Fallback，尽量避免缺字方框。
- **TMP 彩色立体字与教程描边精细适配**：常规白色字面材质（主菜单、侧边栏、横幅等）统一复用无描边清洁母版，同时为彩色 `_FaceColor` 立体字及教程插图配文（`Tutorial_Outline*`）按需克隆材质并应用外扩安全描边，消除多层立体字叠影并保证亮底可读性。
- **紧凑 UI 垂直度量规范化**：自动检测并规范外部 TTF/OTF 过高的 `hhea` 垂直度量（`ascentLine` / `descentLine` / `lineHeight`），防止在固定高度的 `Ellipsis` / `Truncate` 文本框中发生垂直溢出截断。
- **UI.Text BestFit 与固定高度防越界保护**：通过非侵入式 `GetGenerationSettings` 补丁，为低行高比字体（如 `Arial` / `JKG-M_3`）的 `BestFit` 文本框提供 CJK 安全字号上限与紧凑单行垂直居中保护，并为高行高比自定义字体的非 `BestFit` 固定高度文本框（含运行时 `Object.Instantiate` 克隆的弹窗 `UI.Text`）提供行距缩放、`Truncate` 防裁切与缺字回退保护。
- **遮罩与裁剪同步**：字体或材质切换后自动同步 `Mask` / `Stencil` / `Clipping` 状态及 `TMP_SubMeshUI` 子网格，保证 `ScrollMask` / `Viewport` 内文字正常裁剪与滚屏。
- **XUnity.AutoTranslator 深度兼容**：支持动态翻译文本的实时字形补充，绝不改写 `TMP_Text.text`，并通过零宽代理与网格过滤避免末尾 `U+180E` 追踪标记显示为方框。
- **UI.Text 混合回退**：对 `UnityEngine.UI.Text` 使用独立动态字体，遇到缺失字形时优先采用单行混合 Run 或整段回退至原游戏字体，保留正文自定义字体效果。

---

## 安装与使用

### 1. 环境要求

- Koikatsu Sunshine（Mono）
- BepInEx 5.x

### 2. 安装插件

从 [Releases](https://github.com/angel12538/BepInEx---KKS-TTF-FontLoader/releases) 下载 `TTFLoaderMono.dll`，放入游戏的 `BepInEx/plugins/` 目录。

### 3. 放入字体文件

将想使用的单字体 `.ttf` / `.TTF`（或 `.otf` / `.OTF`）字体文件放到**游戏根目录**（与 `KoikatsuSunshine.exe` 同级）：

```text
KoikatsuSunshine/
├─ KoikatsuSunshine.exe
├─ SourceHanSerifSC-Medium.ttf
├─ BepInEx/
│  └─ plugins/
│     └─ TTFLoaderMono.dll
└─ KoikatsuSunshine_Data/
```

启动游戏时插件会自动扫描游戏根目录（优先 `.ttf` / `.TTF`，若无则扫描 `.otf` / `.OTF`）并按名称顺序加载第一个有效字体。建议根目录仅保留一个用于替换的字体文件，避免加载顺序不符合预期。

### 推荐字体

建议使用字符集较完整的 CJK 字体，例如：

- 思源宋体（Source Han Serif） / Noto Serif CJK
- 思源黑体（Source Han Sans） / Noto Sans CJK

> 字体文件受其各自开源或商业许可约束，请从官方渠道自行获取；本仓库与 Release 均不附带任何字体文件。

---

## 技术机制

### 1. TextMesh Pro（TMP）渲染与紧凑 UI 适配

- **动态 FontAsset 与选择性材质克隆**：基于 `TMP_FontAsset.CreateFontAsset` 创建动态 SDF 字体资源（`4096×4096` Atlas、`sampling=32`、`padding=4`），以自定义字体材质为母版；常规白色字面材质（主菜单、侧边栏与横幅等）统一复用无描边清洁母版，避免原生描边侵蚀细笔画或引发 `StencilMaterial` 缓存漂移；仅对带自定义彩色 `_FaceColor` 的立体字与带描边的教程插图配文材质（名称含 `Tutorial_Outline`）按原材质 ID 缓存克隆并迁移颜色与安全外扩描边参数（保持 `safeFaceDilate >= safeOutlineWidth + 0.03f`，防止描边向内吃空笔画），在插件卸载时统一销毁回收。
- **垂直度量规范化**：当外部 TTF 的 `(ascentLine - descentLine)` 或 `lineHeight` 超过 `1.05 × pointSize` 时，优先读取字体 `OS/2` 表的 `sTypoAscender` / `sTypoDescender` 度量对齐 KKS 原生字体（如 `JKG-M_3`）基线，若无有效 `OS/2` 表则回退至 `hhea` 比例缩放至 `1.00 × pointSize`，校正全游戏 TMP 垂直居中基线并防止 `Ellipsis` / `Truncate` 垂直溢出。
- **状态与 H 结算弹窗排版适配**：自动微调 `HStatus` / `HSceneResult` 的标签字号与标题宽度，并将圆球及进度条的百分比数字与 `%` 符号动态对称居中排布，兼容 `0%`、`17%`、`100%` 及 `SetText(string, float)` 实时刷新。
- **Mask / Stencil 同步**：字体或材质变更时同步刷新 `RecalculateClipping()`、`RecalculateMasking()`、`SetMaterialDirty()` 及子级 `TMP_SubMeshUI`，兼容嵌套 `ScrollMask` 裁剪。

### 2. XUnity.AutoTranslator 协同

```text
XUnity.AutoTranslator 翻译文本（保留 U+180E）
                ↓
  TMP_Text.set_text Postfix 预补字形（不修改 text）
                ↓
  自定义 TTF 渲染 + 原游戏 TMP 字体逐字 Fallback
                ↓
  U+180E 零宽代理 + GenerateTextMesh 跳过可见网格
```

插件全程不修改 `TMP_Text.text` 字符串，也不向原 `TMP_FontAsset` 内部表写入伪造条目，既不破坏 XUnity 的翻译缓存与状态追踪，也不会在屏幕上出现 `U+180E` 方框。

### 3. Legacy `UnityEngine.UI.Text`

- **内存封装动态字体（免装系统字体）**：插件会纯托管解析外部单字体 `.ttf` / `.otf` 的 OpenType `head` / `hhea` 垂直度量与 `name` 家族名，在内存中按 Unity `2019.4` 格式封装无压缩 `UnityFS` 动态字体 AssetBundle（`m_ConvertCase = -2`），通过反射调用 `AssetBundle.LoadFromMemory` 加载出真正的动态 `Font` 并立即 `Unload(false)` 释放临时缓冲，无需向 `C:\Windows\Fonts` 安装字体即可支持 `BestFit` 与动态字号。
- **OS 字体严格门禁回退**：仅当内嵌封装不可用（例如多字体打包的 `.ttc` 集合）时，才回退至系统字体路径；且只允许把真实存在于 `Font.GetOSInstalledFontNames()` 中的原始名称传给 `CreateDynamicFontFromOSFont`，避免 Unity 2019 静默返回 `Arial` 幽灵回退字体（无匹配时自动清理临时注册并跳过替换）。
- **非侵入式防越界 / 防裁切保护**：通过 `UnityEngine.UI.Text.GetGenerationSettings(Vector2)` 后置补丁（零堆分配、零日志、仅修改返回的 `TextGenerationSettings` 结构体副本，不改动组件属性），在 `BestFit` 遇低行高比字体（`lineHeight / fontSize < 1.38×`）时收紧 `resizeTextMaxSize` 并将紧凑单行框的 `Upper*` 锚点修正为 `Middle*`；在使用高行高比自定义动态字体的非 `BestFit` 固定高度文本框中，按原字体行高比缩放 `lineSpacing` 并在 `Truncate` 溢出时下调 `fontSize`；对于运行时 `Object.Instantiate` 克隆自已替换字体的 `UI.Text`（如存档覆盖确认弹窗），同样自动沿用已观测到的游戏原生字体与行高比（默认 `1.0`）执行防裁切与缺字回退，并清理克隆残留的孤儿混合 Run 覆盖层。
- **缺字回退**：内嵌字体遇到缺失字形时跳过系统复合字体链，自动走单行混合 Run 渲染或整段回退至原游戏字体，避免出现缺字方框。

---

## 日志排查

插件日志输出至 BepInEx 标准日志文件：

```text
BepInEx/LogOutput.log
```

正常加载时可见类似记录：

```text
[Info :TTF Font Loader (Mono)] Plugin TTF Font Loader (Mono) is loaded!
[Info :TTF Font Loader (Mono)] Embedded dynamic UI.Text font loaded without installing system fonts: name=SourceHanSerifSC-Medium, family=Source Han Serif SC Medium, size=16, lineSpacing=22.992, ascent=18.416, descent=-4.576, lineHeightRatio=1.375
[Info :TTF Font Loader (Mono)] Dynamic UI.Text font ready: SourceHanSerifSC-Medium
[Info :TTF Font Loader (Mono)] [TTFLoader ...][TMP FACEINFO] normalized 'SourceHanSerifSC-Medium' pointSize=32, ascent=...->..., descent=...->..., lineHeight=...->..., capLine=..., meanLine=...
[Info :TTF Font Loader (Mono)] Successfully created TMP dynamic font: SourceHanSerifSC-Medium, atlas=4096x4096, sampling=32, padding=4
[Info :TTF Font Loader (Mono)] Successfully loaded TMP/UI font: SourceHanSerifSC-Medium
```

若外部字体本身的垂直度量已在安全范围内，`[TMP FACEINFO]` 日志会显示 `kept` 而非 `normalized`。

---

## 从源码编译

- **目标框架**：`.NET Framework 4.7.2`
- **构建命令**：

```powershell
dotnet build TTFLoaderMono/TTFLoaderMono.csproj -c Release
```

### 依赖说明

项目使用 BepInEx 5.x NuGet 包（`BepInEx.BaseLib 5.4.19`），并在 `TTFLoaderMono/libs/` 中引用游戏对应版本的程序集（`UnityEngine.AssetBundle` 通过运行时反射调用，无需额外引用程序集）：

- `UnityEngine.dll`
- `UnityEngine.CoreModule.dll`
- `UnityEngine.TextCoreModule.dll`
- `UnityEngine.TextRenderingModule.dll`
- `Unity.TextMeshPro.dll`
- `UnityEngine.UI.dll`
- `0Harmony.dll`

---

## 已知限制

1. 主要面向 **Koikatsu Sunshine（Unity 2019.4 / Mono / TMP 1.4.0）** 适配与验证，用于其他 Unity 版本或游戏时不保证兼容。
2. TMP 1.4.x 不支持多 Atlas 扩展，极端超大字符集仍受单个 `4096×4096` 动态 Atlas 容量上限约束。
3. 少数使用游戏私有字形、图标字体或特殊自定义 Shader / Material 的文本会通过回退机制保留原字体显示。
4. 多字体打包的 `.ttc` 集合文件不支持直接内嵌封装为动态 `UI.Text` 字体；如需使用，请先拆分为单字体 `.ttf` / `.otf`，或为所有用户安装至系统字体目录。

---

## 致谢 / Acknowledgements

特别感谢 **you9you** 开源 [BepInEx-TTFLoaderPlugin](https://github.com/you9you/BepInEx-TTFLoaderPlugin)。本项目基于其 Mono 版本的核心架构持续适配与扩展，感谢原作者提供的坚实基础与开源贡献。

---

## License

本项目采用 **MIT License**，详见 [LICENSE](LICENSE)。发布与二次分发时请保留原作者与本项目的版权及许可证声明。

---

## 免责声明与问题反馈

本项目为非官方社区插件，与 Illusion、Koikatsu Sunshine、BepInEx 及 XUnity.AutoTranslator 官方无隶属关系。使用前建议备份游戏配置。

如需反馈问题，请在 Issue 中附上：

- 游戏版本、BepInEx 版本与 XUnity.AutoTranslator 版本；
- 使用的 TTF 字体名称；
- 完整的 `BepInEx/LogOutput.log`；
- 问题出现的具体场景及截图。
