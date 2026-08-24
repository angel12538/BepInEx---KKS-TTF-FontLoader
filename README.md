# KKS TTF Font Loader (Mono)

一个面向 **Koikatsu Sunshine / KKS（Mono）** 的 BepInEx 字体替换插件。

本项目基于 [you9you/BepInEx-TTFLoaderPlugin](https://github.com/you9you/BepInEx-TTFLoaderPlugin) 的 Mono 版本进行修改与适配，主要用于改善 KKS 中中文 / 日文 TTF 字体的加载、TextMesh Pro（TMP）字体替换、`UnityEngine.UI.Text` 字体替换，以及与 XUnity.AutoTranslator、FreeH / HScene UI 的兼容性。

当前稳定版：**v1.3.1**

---

## 功能

- 从游戏根目录直接加载 `.ttf` / `.TTF` 字体。
- 支持 `UnityEngine.UI.Text` 字体替换。
- 支持 TextMesh Pro（TMP）字体替换。
- 针对中日韩（CJK）字体优化 TMP Dynamic Font Asset。
- 支持 TMP 字符动态加入与原游戏字体 fallback。
- 对 `UI.Text` 缺失字符提供回退处理，尽量避免方框 / tofu 字符。
- 使用 Harmony 监听运行时新创建或重新启用的文本组件。
- 兼容 XUnity.AutoTranslator 动态翻译生成的部分文本。
- 针对 KKS FreeH / HScene 动作选项 UI 提供稳定兼容模式。
- 避免字体 setter 重入造成的无限递归和游戏崩溃。

---

## KKS / FreeH 兼容说明

KKS 的 FreeH / HScene 动作选项位于：

```text
Canvas/ActionSubMenu/...
```

这些 UI 使用了 KKS 自己的 TMP FontAsset、Material、ScrollMask，并且可能同时受到 XUnity.AutoTranslator 的处理。

测试中发现，如果强制将这些 ActionSubMenu 文本替换为运行时生成的自定义 TMP FontAsset，即使：

- 字体已经成功替换；
- Atlas 正常；
- Material 正常；
- TMP Mesh 已经生成；
- GameObject 处于 Active 状态；

最终仍可能出现 **动作选项文字完全不显示** 的情况。

因此从稳定版开始，本插件采用以下策略：

```text
普通 UnityEngine.UI.Text
        ↓
使用用户选择的 TTF

普通 TMP_Text
        ↓
使用用户选择的 TTF

FreeH / HScene
Canvas/ActionSubMenu/*
        ↓
TTFLoader 不进行字体替换
        ↓
继续使用 KKS / XUnity.AutoTranslator 的字体
```

这是当前为了保证游戏稳定性和 FreeH 动作菜单正常显示而做出的有意设计。

> 因此，FreeH / HScene 的动作选项字体可能与游戏其他 UI 的自定义字体不同，这是正常现象，不是插件失效。

---

## 安装

### 1. 安装 BepInEx

本项目当前针对：

- BepInEx 5.x
- Mono 游戏
- .NET Framework 4.7.2

进行构建。

### 2. 安装插件

将编译后的：

```text
TTFLoaderMono.dll
```

放入：

```text
游戏目录/
└─ BepInEx/
   └─ plugins/
      └─ TTFLoaderMono.dll
```

### 3. 放入字体

将需要使用的 `.ttf` 字体放到 **游戏根目录**，也就是与游戏主程序同级的位置。

例如：

```text
KoikatsuSunshine/
├─ KoikatsuSunshine.exe
├─ SourceHanSerifSC-Medium.ttf
├─ BepInEx/
│  └─ plugins/
│     └─ TTFLoaderMono.dll
└─ KoikatsuSunshine_Data/
```

插件启动时会扫描游戏根目录中的 TTF 文件，并尝试加载找到的第一个有效字体。

建议游戏根目录中只保留一个准备使用的 TTF 文件，以避免加载顺序不符合预期。

---

## 字体建议

推荐使用包含较完整中文、日文字符的字体，例如：

- 思源黑体 / Source Han Sans
- 思源宋体 / Source Han Serif
- Noto Sans CJK
- Noto Serif CJK

如果字体本身缺少某些特殊字符、符号或游戏私有字形，插件会尽可能使用原游戏字体进行 fallback。

> 字体文件本身的授权与分发许可由字体作者决定。请不要在 Release 中重新分发没有授权的字体文件。

---

## 与 XUnity.AutoTranslator 配合

本插件可以和 XUnity.AutoTranslator 一起使用。

对于大部分普通 UI：

```text
XUnity 翻译文本
        ↓
TTFLoader 使用自定义 TTF 显示
```

对于 KKS FreeH / HScene 的 `ActionSubMenu`：

```text
XUnity 翻译文本
        ↓
保留 XUnity / KKS 自己的 TMP 字体渲染
```

这样可以避免动作菜单文字消失。

---

## 日志

插件日志通过 BepInEx 输出。

日志文件通常位于：

```text
BepInEx/LogOutput.log
```

正常启动时可以看到类似：

```text
[Info :TTF Font Loader (Mono)] Plugin TTF Font Loader (Mono) is loaded!
[Info :TTF Font Loader (Mono)] Successfully created Dynamic UI.Text font: ...
[Info :TTF Font Loader (Mono)] Successfully created TMP dynamic font: ...
[Info :TTF Font Loader (Mono)] Successfully loaded TMP/UI font: ...
```

进入 FreeH / HScene 动作菜单时，稳定兼容模式第一次触发会输出类似：

```text
[TTFLoader] HScene ActionSubMenu compatibility mode active:
font replacement is skipped for action-option TMP text.
```

看到该日志属于正常行为。

---

## 编译

项目目标框架：

```text
.NET Framework 4.7.2
```

使用：

```powershell
dotnet build -c Release
```

即可进行 Release 编译。

### 主要依赖

项目使用 BepInEx 5.x，并需要引用目标游戏对应版本的 Unity / TMP 程序集，例如：

```text
UnityEngine.dll
UnityEngine.CoreModule.dll
UnityEngine.TextCoreModule.dll
UnityEngine.TextRenderingModule.dll
Unity.TextMeshPro.dll
UnityEngine.UI.dll
0Harmony.dll
```

这些 DLL 应放入项目的：

```text
libs/
```

目录，并确保它们来自与你目标游戏兼容的 Unity / BepInEx 环境。

当前项目的 BepInEx NuGet 依赖为：

```text
BepInEx.BaseLib 5.4.19
BepInEx.PluginInfoProps 2.*
```

---

## 已知限制

1. 当前版本主要针对 **KKS / Koikatsu Sunshine Mono 环境**进行测试和适配。

2. FreeH / HScene 的动作选项 UI 不使用自定义 TTF，而是保留 KKS / XUnity 字体，以保证文字正常显示。

3. TMP 1.4.x 没有较新 TMP 版本中的完整 Multi-Atlas 能力，因此超大字符集仍可能受到动态 Atlas 容量限制。

4. 不同 Unity 版本中的 `UnityEngine` / `TextRenderingModule` / `TextMeshPro` API 可能存在差异，因此将本插件用于其他游戏时不保证可以直接工作。

5. 某些游戏使用私有字形、图标字体或特殊 Material，这类文本可能需要继续使用原游戏字体。

---

## 开发说明

本版本针对 KKS 做了一些额外处理，包括但不限于：

- Unity 2019 Mono 环境下 `UnityEngine.TextRenderingModule` 类型引用兼容；
- `TextAnchor`、`TextGenerator`、`HorizontalWrapMode`、`VerticalWrapMode` 等类型的程序集别名处理；
- Harmony `set_font` 重入保护；
- `UnityEngine.UI.Text` Dynamic Font 创建；
- UI.Text 缺字 fallback；
- TMP Dynamic Font Asset；
- CJK 动态 Atlas 参数调整；
- TMP 原始字体 fallback；
- TMP Material / Atlas 兼容处理；
- XUnity.AutoTranslator 动态 UI 兼容；
- KKS FreeH / HScene ActionSubMenu 稳定兼容策略。

---

## 致谢 / Acknowledgements

### 特别感谢 you9you

本项目是在以下开源项目的基础上进行修改、适配和功能扩展的：

**BepInEx-TTFLoaderPlugin**

原作者：**you9you**

原项目：

https://github.com/you9you/BepInEx-TTFLoaderPlugin

非常感谢 **you9you** 开源并分享 BepInEx-TTFLoaderPlugin。原项目提供了 TTF 字体直接加载、Unity / TextMesh Pro 字体资源创建以及 Mono / IL2CPP 适配的核心思路和代码基础。

**如果没有原项目，本项目也不会存在。**

本项目主要是在原项目 Mono 版本的基础上，根据 KKS / Koikatsu Sunshine 的实际运行环境，对字体加载、UI.Text、TMP、CJK 字体、XUnity.AutoTranslator 以及 FreeH / HScene UI 兼容问题进行了进一步修改和适配。

再次感谢原作者 **you9you** 的工作和开源贡献。

如果本项目对你有帮助，也推荐前往原项目给予 Star 和支持：

https://github.com/you9you/BepInEx-TTFLoaderPlugin

---

## License

本项目基于 [you9you/BepInEx-TTFLoaderPlugin](https://github.com/you9you/BepInEx-TTFLoaderPlugin) 修改。

原项目采用 **MIT License**。

发布本项目时，请保留原项目的版权声明和 MIT License，并遵循原项目许可证要求。

建议本项目同样使用 MIT License，并在仓库中保留：

```text
LICENSE
```

文件。

---

## 免责声明

本项目为非官方社区插件，与 Illusion、KKS / Koikatsu Sunshine、BepInEx、XUnity.AutoTranslator 及原项目作者不存在官方隶属关系。

使用本插件前建议备份游戏和 BepInEx 配置。

由于不同整合包、插件组合、Unity 程序集和 XUnity.AutoTranslator 版本可能不同，本项目无法保证在所有环境下均能正常运行。

---

## 问题反馈

如果遇到问题，建议在提交 Issue 时同时提供：

- 游戏版本；
- BepInEx 版本；
- XUnity.AutoTranslator 版本；
- 使用的 TTF 字体名称；
- `BepInEx/LogOutput.log`；
- 问题出现的具体场景，例如：
  - 标题界面；
  - 角色创建；
  - FreeH；
  - HScene；
  - Studio。

日志信息越完整，越容易定位问题。
