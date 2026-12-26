# KKS TTF Font Loader (Mono)

一个面向 **Koikatsu Sunshine / KKS（Mono）** 的 BepInEx 自定义字体替换插件。

本项目基于 [you9you/BepInEx-TTFLoaderPlugin](https://github.com/you9you/BepInEx-TTFLoaderPlugin) 的 Mono 版本进行适配与重构，直接加载游戏根目录下的 `.ttf` 字体，统一替换游戏中的 `UnityEngine.UI.Text` 与 TextMesh Pro（TMP）文本，全面兼容中文字体、紧凑裁剪界面以及 XUnity.AutoTranslator。

- **适用环境**：Koikatsu Sunshine（Unity 2019.4 / Mono）、BepInEx 5.x（`.NET Framework 4.7.2`）

---

## 核心特性

- **开箱即用**：直接读取游戏根目录中的 `.ttf` / `.TTF` 字体文件，无需提前打包 Unity AssetBundle 或手动制作 TMP FontAsset。
- **全界面覆盖**：同时支持 `UnityEngine.UI.Text` 与 `TextMesh Pro`，并通过 Harmony 监听运行时动态创建、启用与更新的文本。
- **CJK 动态 Atlas 优化**：针对中日韩大字符集配置 `4096×4096` 运行时动态 SDF Atlas，并自动将游戏原生 TMP 字体注册为逐字 Fallback，尽量避免缺字方框。
- **紧凑 UI 垂直度量规范化**：自动检测并规范外部 TTF 过高的 `hhea` 垂直度量（`ascentLine` / `descentLine` / `lineHeight`），防止在固定高度的 `Ellipsis` / `Truncate` 文本框中发生垂直溢出截断。
- **遮罩与裁剪同步**：字体或材质切换后自动同步 `Mask` / `Stencil` / `Clipping` 状态及 `TMP_SubMeshUI` 子网格，保证 `ScrollMask` / `Viewport` 内文字正常裁剪与滚屏。
- **XUnity.AutoTranslator 深度兼容**：支持动态翻译文本的实时字形补充，绝不改写 `TMP_Text.text`，并通过零宽代理与网格过滤避免末尾 `U+180E` 追踪标记显示为方框。
- **UI.Text 混合回退**：对 `UnityEngine.UI.Text` 使用独立动态字体，遇到缺失字形时优先逐字回退至原游戏字体，保留正文自定义字体效果。

---

## 安装与使用

### 1. 环境要求

- Koikatsu Sunshine（Mono）
- BepInEx 5.x

### 2. 安装插件

从 [Releases](https://github.com/angel12538/BepInEx---KKS-TTF-FontLoader/releases) 下载 `TTFLoaderMono.dll`，放入游戏的 `BepInEx/plugins/` 目录。

### 3. 放入字体文件

将想使用的 `.ttf`（或 `.TTF`）字体文件放到**游戏根目录**（与 `KoikatsuSunshine.exe` 同级）：

```text
KoikatsuSunshine/
├─ KoikatsuSunshine.exe
├─ SourceHanSerifSC-Medium.ttf
├─ BepInEx/
│  └─ plugins/
│     └─ TTFLoaderMono.dll
└─ KoikatsuSunshine_Data/
```

启动游戏时插件会自动扫描游戏根目录并加载第一个有效的 TTF 字体。建议根目录仅保留一个用于替换的 TTF 文件，避免加载顺序不符合预期。

### 推荐字体

建议使用字符集较完整的 CJK 字体，例如：

- 思源宋体（Source Han Serif） / Noto Serif CJK
- 思源黑体（Source Han Sans） / Noto Sans CJK

> 字体文件受其各自开源或商业许可约束，请从官方渠道自行获取；本仓库与 Release 均不附带任何字体文件。

---

## 技术机制

### 1. TextMesh Pro（TMP）渲染与紧凑 UI 适配

- **动态 FontAsset 与材质隔离**：基于 `TMP_FontAsset.CreateFontAsset` 创建动态 SDF 字体资源，使用独立清洁材质并一次性初始化，避免原游戏 Outline / Underlay 参数干扰以及重复初始化导致的 `StencilMaterial` 缓存漂移。
- **垂直度量规范化**：当外部 TTF 的 `(ascentLine - descentLine)` 或 `lineHeight` 超过 `1.05 × pointSize` 时，按原字体的上下比例规范至 `1.00 × pointSize`，与 KKS 原生字体（如 `JKG-M_3`）的垂直度量保持一致，确保固定高度的 `Ellipsis` / `Truncate` 文本正常排版且不触发垂直溢出。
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

插件会临时向当前 Windows 会话注册字体资源以创建真正的动态 `Font`（支持 BestFit 与动态字号，并在退出时自动注销），不永久安装到系统字体目录。当文本包含自定义 TTF 缺失的字符时，自动采用复合回退或单行混合 Run 渲染，仅对缺失字符回退到原游戏字体。

---

## 日志排查

插件日志输出至 BepInEx 标准日志文件：

```text
BepInEx/LogOutput.log
```

正常加载时可见类似记录：

```text
[Info :TTF Font Loader (Mono)] Plugin TTF Font Loader (Mono) is loaded!
[Info :TTF Font Loader (Mono)] Dynamic UI.Text font ready: ...
[Info :TTF Font Loader (Mono)] [TTFLoader ...][TMP FACEINFO] normalized 'SourceHanSerifSC-Medium' pointSize=32, ascent=...->..., descent=...->..., lineHeight=...->..., capLine=..., meanLine=...
[Info :TTF Font Loader (Mono)] Successfully created TMP dynamic font: SourceHanSerifSC-Medium, atlas=4096x4096, sampling=32, padding=3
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

项目使用 BepInEx 5.x NuGet 包（`BepInEx.BaseLib 5.4.19`、`BepInEx.PluginInfoProps 2.*`），并在 `TTFLoaderMono/libs/` 中引用游戏对应版本的程序集：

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
