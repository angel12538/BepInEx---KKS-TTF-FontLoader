extern alias textrender;

using Font = textrender::UnityEngine.Font;
using TextAnchor = textrender::UnityEngine.TextAnchor;
using TextGenerator = textrender::UnityEngine.TextGenerator;
using HorizontalWrapMode = textrender::UnityEngine.HorizontalWrapMode;
using VerticalWrapMode = textrender::UnityEngine.VerticalWrapMode;
using TextGenerationSettings = textrender::UnityEngine.TextGenerationSettings;

using BepInEx;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Drawing.Text;
using TMPro;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using System.Reflection;
using System.Reflection.Emit;
using UnityEngine;
using UnityEngine.SceneManagement;
using HarmonyLib;

namespace TTFLoaderMono
{
    [BepInPlugin(PLUGIN_GUID, PLUGIN_NAME, PLUGIN_VERSION)]
    public class TTFLoaderPlugin : BaseUnityPlugin
    {
        public const string PLUGIN_GUID = "com.github.angel12538.kks.ttfloader";
        public const string PLUGIN_NAME = "TTF Font Loader (Mono)";
        public const string PLUGIN_VERSION = "2.2.5";

        private static string fontsDirectory;
        private static TTFLoaderPlugin Instance;
        private Harmony harmony;

        // Harmony 会拦截 set_font；插件自己设置 font 时必须阻止 Postfix 再次进入，
        // 否则会形成 set_font -> Postfix -> Apply -> set_font 的无限递归。
        [ThreadStatic] private static bool applyingUIFont;
        [ThreadStatic] private static bool applyingTMPFont;

        // 记录已经修复过 TMP 字体材质/Atlas 的实例，避免重复刷日志。
        // TMP 1.4.x 没有后续版本的 Multi-Atlas 支持；本版不再运行时 ClearFontAssetData。
        // 对 CJK 字体，64/5 在 4096 atlas 中实际只能容纳约 700 多个 glyph；
        // 使用更小的 SDF sampling / padding 可以显著提高容量，同时仍足够覆盖 KKS 常见 UI 字号。
        private const int TMP_SAMPLING_POINT_SIZE = 32;
        private const int TMP_ATLAS_PADDING = 4;
        private const int TMP_ATLAS_SIZE = 4096;

        // 缺字日志只保留有限条，避免 atlas 满时日志洪泛 / FINDSTR 写入错误。
        private const int TMP_MISSING_LOG_LIMIT = 80;
        private static int tmpMissingLogCount;

        // 以 custom font 的 TMP Material 为母版：除自定义彩色 _FaceColor 材质外，
        // 亦为教程插图配文材质（名称含 Tutorial_Outline 且带描边）按需克隆并迁移颜色与安全外描边参数，
        // 其余白色字面材质（主菜单、侧边栏、横幅等）统一复用无描边母版，避免纹理/Shader 污染字体并保持菜单纯净。
        private static readonly HashSet<int> loggedMissingTMPCodePoints = new HashSet<int>();

        // 用于替换 UnityEngine.UI.Text 组件的字体
        private static Font dynamicFont;
        // dynamicFont 是否来自 Windows 系统字体目录（仅此时允许使用 CreateDynamicFontFromOSFont 组合 fallback）。
        private static bool dynamicFontFromOS;
        // dynamicFont 是否由内存 AssetBundle 直接封装外部 TTF/OTF 字节生成（免装系统字体）。
        private static bool dynamicFontIsEmbedded;
        // 当前 dynamicFont 的 lineHeight / fontSize 比值，用于固定高度 UI.Text 的防裁切保护。
        private static float dynamicFontLineHeightRatio;
        // UI.Text 字体被跳过时的警告只打印一次，避免重复刷日志。
        private static bool loggedUISkippedDynamicFontWarning;

        // 用于替换 TextMesh Pro 文本的字体
        private static TMP_FontAsset dynamicTMPFont;
        // custom font TMP 动态 Atlas 的真实纹理。
        private static Texture runtimeTMPAtlas;
        // TMP Material 只在 material/atlas 实例变化时准备一次，避免 StencilMaterial 缓存漂移与日志洪泛。
        private static int preparedTMPMaterialId;
        private static int preparedTMPAtlasId;
        private static readonly HashSet<string> loggedTMPMaterialOriginalNames = new HashSet<string>();
        // 记录每个 TMP_Text 原始 FontAsset / Material，用于建立 fallback 并避免重复替换。
        private static readonly Dictionary<int, TMP_FontAsset> originalTMPFontByInstanceId = new Dictionary<int, TMP_FontAsset>();
        private static readonly Dictionary<int, Material> originalTMPMaterialByInstanceId = new Dictionary<int, Material>();
        private static readonly Dictionary<int, Material> customTMPMaterialByOriginalId = new Dictionary<int, Material>();
        private static readonly HashSet<int> ownedCustomTMPMaterialIds = new HashSet<int>();

        // UI.Text 没有 TMP 那样的 FontAsset fallback table。
        // 因此必须记住每个 Text 原来的字体：当自定义 TTF 缺少某个 glyph 时，
        // 让该 Text 整体回退到原游戏字体，避免显示 tofu 方框。
        private static readonly Dictionary<int, Font> originalUIFontByInstanceId = new Dictionary<int, Font>();
        // 记录观测到的游戏原生 UI.Text 字体及其行高比（优先非 Arial 游戏字体），
        // 供运行时 Object.Instantiate 克隆自已替换字体的 UI.Text（如存档确认弹窗）回退使用。
        private static Font fallbackOriginalUIFont;
        private static float fallbackOriginalUIFontRatio;
        private static readonly HashSet<int> loggedUnsupportedUICodePoints = new HashSet<int>();
        // 已知可被当前 dynamicFont 渲染的字符，避免逐帧重复 HasCharacter 查询。
        private static readonly HashSet<char> knownPresentUIChars = new HashSet<char>();

        // TMP 支持 per-character fallback。这里记录已加入 dynamicTMPFont 的原始 TMP 字体，
        // 防止重复添加同一个 FontAsset。
        private static readonly HashSet<int> registeredTMPFallbackInstanceIds = new HashSet<int>();
        // 缓存已完成 HStatus / HSceneResult 排版调整的静态 TMP 节点及上次百分比文本。
        private static readonly HashSet<int> adjustedHStatusStaticIds = new HashSet<int>();
        private static readonly Dictionary<int, string> lastHStatusPercentTextById = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> lastHStatusFormattedTextById = new Dictionary<int, string>();
        // 已知可被当前 dynamicTMPFont 渲染的字符，避免逐帧重复 HasCharacter 查询。
        private static readonly HashSet<char> knownPresentTMPChars = new HashSet<char>();
        // U+180E 的代理 Character 缓存：只缓存“对象”，绝不把代理写回 FontAsset 的任何 table。
        private static readonly Dictionary<int, TMP_Character> tmpU180EProxyCharacters =
            new Dictionary<int, TMP_Character>();

        private static int tmpU180EProxyLogCount;
        private const int TMP_U180E_PROXY_LOG_LIMIT = 8;


        // Legacy UI.Text 本身没有像 TMP 那样的任意 FontAsset fallback table。
        // 支持 Legacy UI.Text 的混合字体 run 渲染：
        // 普通字符使用自定义 Dynamic Font，缺失字符仅使用该 Text 原来的游戏字体。
        // 对不适合安全拆分的复杂文本（多行 / 富文本）才保留整条回退作为最终兜底。
        private sealed class MixedUITextState
        {
            public UnityEngine.UI.Text Source;
            public Font OriginalFont;
            public GameObject OverlayRoot;
            public Color SourceColor = Color.white;
            public string LastText;
        }

        private sealed class UIFontRun
        {
            public string Text;
            public Font Font;
            public bool IsFallback;
        }

        private static readonly Dictionary<int, MixedUITextState> mixedUIStates = new Dictionary<int, MixedUITextState>();
        private static readonly Dictionary<int, Font> compositeUIFontByOriginalFontId = new Dictionary<int, Font>();

        // UI.Text 使用真正的 Dynamic Font，以支持 BestFit、运行时字号和样式。
        // UI.Text 与 TMP 使用独立的字体对象，两条路径互不干扰。
        //
        // AddFontResourceEx(flags = 0) 只是把字体临时加入当前 Windows 会话的字体资源表，
        // 不会把字体文件复制到 Windows Fonts，也不会永久安装。插件销毁时会主动 RemoveFontResourceEx。
        private const uint FONT_RESOURCE_SHARED = 0x0;
        private const uint WM_FONTCHANGE = 0x001D;
        private const uint SMTO_ABORTIFHUNG = 0x0002;
        private static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);

        private static string registeredUIFontPath;
        private static int registeredUIFontFaceCount;

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern int AddFontResourceEx(string lpszFilename, uint fl, IntPtr pdv);

        [DllImport("gdi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RemoveFontResourceEx(string lpFileName, uint fl, IntPtr pdv);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hWnd,
            uint Msg,
            IntPtr wParam,
            IntPtr lParam,
            uint fuFlags,
            uint uTimeout,
            out IntPtr lpdwResult);

        private static string NormalizeFontName(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;

            var sb = new StringBuilder(value.Length);
            foreach (char ch in value)
            {
                if (char.IsLetterOrDigit(ch))
                    sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        private static void AddCandidate(List<string> candidates, string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            foreach (string existing in candidates)
            {
                if (string.Equals(existing, value, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            candidates.Add(value);
        }

        /// <summary>
        /// 只读取 TTF 内部的 family name，不在这里注册字体。
        /// </summary>
        private string ReadFontFamilyName(string ttfPath)
        {
            try
            {
                using (var collection = new PrivateFontCollection())
                {
                    collection.AddFontFile(ttfPath);
                    if (collection.Families != null && collection.Families.Length > 0)
                    {
                        string familyName = collection.Families[0].Name;
                        Logger.LogInfo($"Detected TTF family name: {familyName}");
                        return familyName;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Unable to read TTF family name: {ex.Message}");
            }

            return null;
        }

        private void BroadcastFontChange()
        {
            try
            {
                IntPtr result;
                SendMessageTimeout(
                    HWND_BROADCAST,
                    WM_FONTCHANGE,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    SMTO_ABORTIFHUNG,
                    1000,
                    out result);
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"WM_FONTCHANGE broadcast failed (non-fatal): {ex.Message}");
            }
        }

        /// <summary>
        /// 为 UI.Text 的 Dynamic Font 临时注册字体。
        /// 使用 flags=0 的原因：Unity 2019 的 CreateDynamicFontFromOSFont 看不到 FR_PRIVATE 字体，
        /// 但会查询 Windows 当前字体资源表。注册只持续到本次运行，OnDestroy 会主动移除。
        /// </summary>
        private bool RegisterFontForDynamicUI(string ttfPath)
        {
            if (string.Equals(registeredUIFontPath, ttfPath, StringComparison.OrdinalIgnoreCase)
                && registeredUIFontFaceCount > 0)
                return true;

            UnregisterDynamicUIFont();

            try
            {
                int added = AddFontResourceEx(ttfPath, FONT_RESOURCE_SHARED, IntPtr.Zero);
                if (added <= 0)
                {
                    Logger.LogWarning($"AddFontResourceEx(shared) failed for UI.Text font: {ttfPath}. Win32Error={Marshal.GetLastWin32Error()}");
                    return false;
                }

                registeredUIFontPath = ttfPath;
                registeredUIFontFaceCount = added;
                BroadcastFontChange();
                Logger.LogInfo($"Temporarily registered font for Dynamic UI.Text: faces={added}");
                return true;
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Temporary Dynamic UI font registration failed: {ex.Message}");
                return false;
            }
        }

        private void UnregisterDynamicUIFont()
        {
            if (string.IsNullOrEmpty(registeredUIFontPath))
                return;

            try
            {
                RemoveFontResourceEx(registeredUIFontPath, FONT_RESOURCE_SHARED, IntPtr.Zero);

                BroadcastFontChange();
                Logger.LogInfo("Removed temporary Dynamic UI.Text font registration.");
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"Unable to remove temporary font registration (non-fatal): {ex.Message}");
            }
            finally
            {
                registeredUIFontPath = null;
                registeredUIFontFaceCount = 0;
            }
        }

        private static readonly HashSet<string> GenericStyleSuffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "regular", "normal", "medium", "book", "roman",
            "bold", "semibold", "demibold", "extrabold", "ultrabold", "black", "heavy",
            "light", "extralight", "ultralight", "thin",
            "italic", "oblique",
            "condensed", "semicondensed", "narrow", "expanded",
            "variable", "vf"
        };

        private static string MakeReadableFileName(string fontName)
        {
            return (fontName ?? string.Empty).Replace('-', ' ').Replace('_', ' ').Trim();
        }

        /// <summary>
        /// 从文件名中只移除通用的字重/字形后缀。
        /// 这里没有任何具体字体名称，因此对任意 TTF 都适用。
        /// 例如 XxxFont-SemiBold -> XxxFont，Foo_Italic -> Foo。
        /// </summary>
        private static string StripGenericStyleSuffixes(string fontName)
        {
            string readable = MakeReadableFileName(fontName);
            if (string.IsNullOrEmpty(readable))
                return readable;

            string[] parts = readable.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int end = parts.Length;
            while (end > 1 && GenericStyleSuffixes.Contains(parts[end - 1]))
                end--;

            if (end == parts.Length)
                return readable;

            return string.Join(" ", parts, 0, end);
        }

        private static HashSet<string> GetOSFontNamesSafe()
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                string[] names = Font.GetOSInstalledFontNames();
                if (names != null)
                {
                    foreach (string name in names)
                    {
                        if (!string.IsNullOrWhiteSpace(name))
                            result.Add(name);
                    }
                }
            }
            catch
            {
                // 调用方会继续使用 TTF 内部 family name / 文件名候选，不把枚举失败视为致命错误。
            }
            return result;
        }

        private static bool GenericNameMatches(string osName, string familyName, string fontName, string strippedFileName)
        {
            string n = NormalizeFontName(osName);
            if (string.IsNullOrEmpty(n))
                return false;

            string family = NormalizeFontName(familyName);
            string file = NormalizeFontName(fontName);
            string stripped = NormalizeFontName(strippedFileName);

            if (!string.IsNullOrEmpty(family) && n == family)
                return true;
            if (!string.IsNullOrEmpty(stripped) && n == stripped)
                return true;
            if (!string.IsNullOrEmpty(file) && n == file)
                return true;

            // 对文件名与系统显示名的轻微差异做通用容错。
            // 仅在名称长度足够时做 contains，避免过短名称误匹配到无关字体。
            if (!string.IsNullOrEmpty(family) && family.Length >= 5 && (n.Contains(family) || family.Contains(n)))
                return true;
            if (!string.IsNullOrEmpty(stripped) && stripped.Length >= 5 && (n.Contains(stripped) || stripped.Contains(n)))
                return true;

            return false;
        }

        private static ushort ReadUInt16BE(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset + 2 > data.Length)
                return 0;
            return (ushort)((data[offset] << 8) | data[offset + 1]);
        }

        private static uint ReadUInt32BE(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset + 4 > data.Length)
                return 0;
            return ((uint)data[offset] << 24)
                 | ((uint)data[offset + 1] << 16)
                 | ((uint)data[offset + 2] << 8)
                 | data[offset + 3];
        }

        private static short ReadInt16BE(byte[] data, int offset)
        {
            if (data == null || offset < 0 || offset + 2 > data.Length)
                return 0;
            return (short)((data[offset] << 8) | data[offset + 1]);
        }

        /// <summary>
        /// 纯托管读取单字体 TTF/OTF 的 head/hhea 指标；TTC 集合与异常格式均安全降级返回 false。
        /// </summary>
        private static bool TryReadTTFHheaMetrics(
            byte[] fontBytes,
            out int unitsPerEm,
            out int ascender,
            out int descender,
            out int lineGap)
        {
            unitsPerEm = 0;
            ascender = 0;
            descender = 0;
            lineGap = 0;

            try
            {
                if (fontBytes == null || fontBytes.Length < 12)
                    return false;

                uint sfntVersion = ReadUInt32BE(fontBytes, 0);
                if (sfntVersion != 0x00010000u && sfntVersion != 0x74727565u && sfntVersion != 0x4F54544Fu)
                    return false;

                int numTables = ReadUInt16BE(fontBytes, 4);
                if (numTables < 1 || numTables > 256)
                    return false;
                if (12L + (long)numTables * 16L > fontBytes.Length)
                    return false;

                bool foundHead = false;
                bool foundHhea = false;

                for (int i = 0; i < numTables; i++)
                {
                    int p = 12 + i * 16;
                    uint offset = ReadUInt32BE(fontBytes, p + 8);
                    uint length = ReadUInt32BE(fontBytes, p + 12);

                    if (fontBytes[p] == (byte)'h' && fontBytes[p + 1] == (byte)'e'
                        && fontBytes[p + 2] == (byte)'a' && fontBytes[p + 3] == (byte)'d')
                    {
                        if (length >= 20u && (ulong)offset + 20UL <= (ulong)fontBytes.Length)
                        {
                            unitsPerEm = ReadUInt16BE(fontBytes, (int)offset + 18);
                            foundHead = true;
                        }
                    }
                    else if (fontBytes[p] == (byte)'h' && fontBytes[p + 1] == (byte)'h'
                        && fontBytes[p + 2] == (byte)'e' && fontBytes[p + 3] == (byte)'a')
                    {
                        if (length >= 10u && (ulong)offset + 10UL <= (ulong)fontBytes.Length)
                        {
                            ascender = ReadInt16BE(fontBytes, (int)offset + 4);
                            descender = ReadInt16BE(fontBytes, (int)offset + 6);
                            lineGap = ReadInt16BE(fontBytes, (int)offset + 8);
                            foundHhea = true;
                        }
                    }
                }

                return foundHead && foundHhea && unitsPerEm > 0 && (ascender - descender + lineGap) > 0;
            }
            catch
            {
                unitsPerEm = 0;
                ascender = 0;
                descender = 0;
                lineGap = 0;
                return false;
            }
        }

        private static bool TryReadTTFOS2TypoMetrics(byte[] fontBytes, out int unitsPerEm, out int typoAscender, out int typoDescender, out int typoLineGap)
        {
            unitsPerEm = 0;
            typoAscender = 0;
            typoDescender = 0;
            typoLineGap = 0;

            try
            {
                if (fontBytes == null || fontBytes.Length < 12)
                    return false;

                uint sfntVersion = ReadUInt32BE(fontBytes, 0);
                if (sfntVersion != 0x00010000u && sfntVersion != 0x74727565u && sfntVersion != 0x4F54544Fu)
                    return false;

                int numTables = ReadUInt16BE(fontBytes, 4);
                if (numTables < 1 || numTables > 256)
                    return false;
                if (12L + (long)numTables * 16L > fontBytes.Length)
                    return false;

                bool foundHead = false;
                bool foundOS2 = false;

                for (int i = 0; i < numTables; i++)
                {
                    int p = 12 + i * 16;
                    uint offset = ReadUInt32BE(fontBytes, p + 8);
                    uint length = ReadUInt32BE(fontBytes, p + 12);

                    if (fontBytes[p] == (byte)'h' && fontBytes[p + 1] == (byte)'e'
                        && fontBytes[p + 2] == (byte)'a' && fontBytes[p + 3] == (byte)'d')
                    {
                        if (length >= 20u && (ulong)offset + 20UL <= (ulong)fontBytes.Length)
                        {
                            unitsPerEm = ReadUInt16BE(fontBytes, (int)offset + 18);
                            foundHead = true;
                        }
                    }
                    else if (fontBytes[p] == (byte)'O' && fontBytes[p + 1] == (byte)'S'
                        && fontBytes[p + 2] == (byte)'/' && fontBytes[p + 3] == (byte)'2')
                    {
                        if (length >= 74u && (ulong)offset + 74UL <= (ulong)fontBytes.Length)
                        {
                            typoAscender = ReadInt16BE(fontBytes, (int)offset + 68);
                            typoDescender = ReadInt16BE(fontBytes, (int)offset + 70);
                            typoLineGap = ReadInt16BE(fontBytes, (int)offset + 72);
                            foundOS2 = true;
                        }
                    }
                }

                return foundHead && foundOS2 && unitsPerEm > 0 && typoAscender > 0 && typoDescender < 0 && (typoAscender - typoDescender) > 0;
            }
            catch
            {
                unitsPerEm = 0;
                typoAscender = 0;
                typoDescender = 0;
                typoLineGap = 0;
                return false;
            }
        }

        // 极简定长缓冲区游标，显式控制大小端与 4/8 字节对齐，避免 MemoryStream 扩容导致内存翻倍。
        private sealed class BundleCursor
        {
            private readonly byte[] buffer;
            private readonly int origin;
            private int pos;

            public BundleCursor(byte[] buffer, int start = 0)
            {
                this.buffer = buffer;
                this.origin = start;
                this.pos = start;
            }

            public int Position
            {
                get { return pos; }
            }

            public int RelativePosition
            {
                get { return pos - origin; }
            }

            public void U8(byte value)
            {
                buffer[pos++] = value;
            }

            public void U16BE(ushort value)
            {
                buffer[pos++] = (byte)(value >> 8);
                buffer[pos++] = (byte)value;
            }

            public void I16LE(short value)
            {
                ushort u = unchecked((ushort)value);
                buffer[pos++] = (byte)u;
                buffer[pos++] = (byte)(u >> 8);
            }

            public void U32BE(uint value)
            {
                buffer[pos++] = (byte)(value >> 24);
                buffer[pos++] = (byte)(value >> 16);
                buffer[pos++] = (byte)(value >> 8);
                buffer[pos++] = (byte)value;
            }

            public void I32BE(int value)
            {
                U32BE(unchecked((uint)value));
            }

            public void I64BE(long value)
            {
                ulong u = unchecked((ulong)value);
                for (int shift = 56; shift >= 0; shift -= 8)
                    buffer[pos++] = (byte)(u >> shift);
            }

            public void U32LE(uint value)
            {
                buffer[pos++] = (byte)value;
                buffer[pos++] = (byte)(value >> 8);
                buffer[pos++] = (byte)(value >> 16);
                buffer[pos++] = (byte)(value >> 24);
            }

            public void I32LE(int value)
            {
                U32LE(unchecked((uint)value));
            }

            public void I64LE(long value)
            {
                ulong u = unchecked((ulong)value);
                for (int shift = 0; shift <= 56; shift += 8)
                    buffer[pos++] = (byte)(u >> shift);
            }

            public void F32LE(float value)
            {
                U32LE(BitConverter.ToUInt32(BitConverter.GetBytes(value), 0));
            }

            public void Bytes(byte[] data)
            {
                if (data == null || data.Length == 0)
                    return;
                Buffer.BlockCopy(data, 0, buffer, pos, data.Length);
                pos += data.Length;
            }

            public void Pad(int alignment)
            {
                int rem = (pos - origin) % alignment;
                if (rem == 0)
                    return;
                int pad = alignment - rem;
                for (int i = 0; i < pad; i++)
                    buffer[pos++] = 0;
            }

            public void StringLE(string value)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
                I32LE(bytes.Length);
                Bytes(bytes);
                Pad(4);
            }

            public void CString(string value)
            {
                byte[] bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
                Bytes(bytes);
                U8(0);
            }

            public void HexBytes(string hex)
            {
                for (int i = 0; i + 1 < hex.Length; i += 2)
                    buffer[pos++] = Convert.ToByte(hex.Substring(i, 2), 16);
            }
        }

        private static int AlignUp(int value, int alignment)
        {
            return (value + alignment - 1) & ~(alignment - 1);
        }

        private static int SerializedStringSize(string value)
        {
            int byteCount = Encoding.UTF8.GetByteCount(value ?? string.Empty);
            return 4 + AlignUp(byteCount, 4);
        }

        /// <summary>
        /// 在内存中将单字体 TTF/OTF 字节封装为无压缩 UnityFS v6 + SerializedFile v21 AssetBundle，
        /// 对齐 KKS Unity 2019.4.9f1 的原生动态字体序列化格式（m_ConvertCase = -2）。
        /// 全程纯 C#、无 Unity 运行时依赖；单次分配最终 byte[]，不使用 MemoryStream。
        /// </summary>
        private static byte[] BuildEmbeddedDynamicFontBundle(
            byte[] fontBytes,
            string fontName,
            string primaryFamilyName,
            float fontSize,
            float lineSpacing,
            float ascent,
            float descent,
            string cabName,
            string bundleName,
            string assetPath,
            string engineVersion)
        {
            if (fontBytes == null || fontBytes.Length == 0)
                return null;

            fontName = string.IsNullOrEmpty(fontName) ? "EmbeddedDynamicFont" : fontName;
            cabName = string.IsNullOrEmpty(cabName) ? "CAB-EmbeddedDynamicFont" : cabName;
            bundleName = string.IsNullOrEmpty(bundleName) ? "ttfloader_font" : bundleName;
            assetPath = string.IsNullOrEmpty(assetPath) ? "assets/ttfloader/dynamicfont.ttf" : assetPath;
            engineVersion = string.IsNullOrEmpty(engineVersion) ? "2019.4.9f1" : engineVersion;
            bool hasFamilyName = !string.IsNullOrEmpty(primaryFamilyName);

            // ---- 1. 精确计算 4 个对象的字节长度 ----
            // Object 1: AssetBundle (classId 142)
            int obj1Size = SerializedStringSize(bundleName); // m_Name
            obj1Size += 4 + 3 * 12; // m_PreloadTable: count + 3 * (fileID + pathID)
            obj1Size += 4 + SerializedStringSize(assetPath) + 20; // m_Container: key + value
            obj1Size += 20; // m_MainAsset
            obj1Size += 4; // m_RuntimeCompatibility
            obj1Size += SerializedStringSize(bundleName); // m_AssetBundleName
            obj1Size += 4; // m_Dependencies
            obj1Size += 4; // m_IsStreamedSceneAssetBundle (byte + 3 pad)
            obj1Size += 4; // m_ExplicitDataLayout
            obj1Size += 4; // m_PathFlags
            obj1Size += 4; // m_SceneHashes

            // Object 2: Texture2D (classId 28)，固定 108 字节
            int obj2Size = 16 // "Font Texture"
                + 4 + 4 + 4 * 4 + 4 + 4 + 4 + 4 + 4 + 6 * 4 + 2 * 4 + 4 + 3 * 4;

            // Object 3: Material (classId 21)，固定 136 字节
            int obj3Size = 20 // "Font Material"
                + 12 // m_Shader
                + 4 + 4 + 4 + 4 // m_ShaderKeywords, m_LightmapFlags, instancing flags, m_CustomRenderQueue
                + 4 + 4 // stringTagMap, disabledShaderPasses
                + 4 + 12 + 12 + 8 + 8 // m_SavedProperties.m_TexEnvs: count + "_MainTex" + PPtr + Scale + Offset
                + 4 + 4 + 12 + 16; // m_Floats, m_Colors: count + "_Color" + RGBA

            // Object 4: Font (classId 128)
            int obj4Size = SerializedStringSize(fontName)
                + 4 + 12 + 4 + 12 + 4 + 4 + 4 + 4 + 4 + 4 + 4 + 4 // 含 m_PixelScale 共 8 个 4 字节字段
                + 4 + AlignUp(fontBytes.Length, 4) // m_FontData
                + 4 + 4 + 4
                + 4 + (hasFamilyName ? SerializedStringSize(primaryFamilyName) : 0)
                + 4 + 4 + 1 + 1;

            // ---- 2. 精确计算 SerializedFile v21 元数据长度 ----
            int metaSize = Encoding.UTF8.GetByteCount(engineVersion) + 1; // CString(engineVersion)
            metaSize += 4; // targetPlatform
            metaSize += 1; // enableTypeTree
            metaSize += 4; // types count
            metaSize += 4 * (4 + 1 + 2 + 16); // 4 * SerializedType
            metaSize += 4; // objects count
            for (int i = 0; i < 4; i++)
            {
                metaSize = AlignUp(metaSize, 4); // 每条对象记录前对齐到 4 字节
                metaSize += 8 + 4 + 4 + 4; // pathID, byteStart, byteSize, typeIndex
            }
            metaSize += 4; // scriptTypes count
            metaSize += 4; // externals count
            metaSize += 1 + 16 + 4 + Encoding.UTF8.GetByteCount("Library/unity default resources") + 1;
            metaSize += 4; // refTypes count
            metaSize += 1; // userInformation

            int headerSize = 8 + 4 + 6 + (Encoding.UTF8.GetByteCount(engineVersion) + 1) + 8 + 4 + 4 + 4;
            int blocksInfoLen = 16 + 4 + (4 + 4 + 2) + 4 + (8 + 8 + 4 + Encoding.UTF8.GetByteCount(cabName) + 1);
            int sfStart = headerSize + blocksInfoLen;
            int dataOffset = Math.Max(4096, AlignUp(20 + metaSize, 16));

            int[] objSizes = new int[] { obj1Size, obj2Size, obj3Size, obj4Size };
            int[] objStarts = new int[4];
            int dataBlobSize = 0;
            for (int i = 0; i < 4; i++)
            {
                dataBlobSize = AlignUp(dataBlobSize, 8);
                objStarts[i] = dataBlobSize;
                dataBlobSize += objSizes[i];
            }

            int sfSize = dataOffset + dataBlobSize;

            // ---- 3. 精确计算 UnityFS v6 外壳长度并一次性分配 ----
            int totalBundleSize = headerSize + blocksInfoLen + sfSize;
            byte[] bundle = new byte[totalBundleSize];

            // ---- 4. 写入 SerializedFile 数据区（4 个对象，相对 dataOffset 8 字节对齐） ----
            var data = new BundleCursor(bundle, sfStart + dataOffset);

            // Object 1: AssetBundle (pathID = 1, typeIndex = 0)
            data.StringLE(bundleName); // m_Name
            data.I32LE(3); // m_PreloadTable
            data.I32LE(0); data.I64LE(2L);
            data.I32LE(0); data.I64LE(3L);
            data.I32LE(0); data.I64LE(4L);
            data.I32LE(1); // m_Container
            data.StringLE(assetPath);
            data.I32LE(0); data.I32LE(3); data.I32LE(0); data.I64LE(4L);
            data.I32LE(0); data.I32LE(3); data.I32LE(0); data.I64LE(4L); // m_MainAsset
            data.U32LE(1u); // m_RuntimeCompatibility
            data.StringLE(bundleName); // m_AssetBundleName
            data.I32LE(0); // m_Dependencies
            data.U8(0); data.Pad(4); // m_IsStreamedSceneAssetBundle
            data.I32LE(0); // m_ExplicitDataLayout
            data.I32LE(0); // m_PathFlags
            data.I32LE(0); // m_SceneHashes

            data.Pad(8); // Object 2: Texture2D (pathID = 2, typeIndex = 1)
            data.StringLE("Font Texture");
            data.I32LE(4); // m_ForcedFallbackFormat
            data.U8(0); data.Pad(4); // m_DownscaleFallback
            data.I32LE(0); // m_Width
            data.I32LE(0); // m_Height
            data.I32LE(0); // m_CompleteImageSize
            data.I32LE(4); // m_TextureFormat
            data.I32LE(1); // m_MipCount
            data.U8(0); data.U8(0); data.U8(0); data.U8(0); // flags
            data.I32LE(0); // m_StreamingMipmapsPriority
            data.I32LE(0); // m_ImageCount
            data.I32LE(2); // m_TextureDimension
            data.I32LE(1); data.I32LE(1); data.F32LE(0f); // m_FilterMode, m_Aniso, m_MipBias
            data.I32LE(0); data.I32LE(0); data.I32LE(0); // m_WrapU/V/W
            data.I32LE(0); data.I32LE(0); // m_LightmapFormat, m_ColorSpace
            data.U32LE(0u); // image data length
            data.U32LE(0u); data.U32LE(0u); data.U32LE(0u); // m_StreamData: offset, size, path

            data.Pad(8); // Object 3: Material (pathID = 3, typeIndex = 2)
            data.StringLE("Font Material");
            data.I32LE(1); data.I64LE(10101L); // m_Shader -> GUI/Text Shader
            data.U32LE(0u); // m_ShaderKeywords
            data.U32LE(4u); // m_LightmapFlags
            data.U8(0); data.U8(0); data.Pad(4); // m_EnableInstancingVariants, m_DoubleSidedGI
            data.I32LE(-1); // m_CustomRenderQueue
            data.U32LE(0u); // stringTagMap
            data.U32LE(0u); // disabledShaderPasses
            data.U32LE(1u); // m_SavedProperties.m_TexEnvs
            data.StringLE("_MainTex");
            data.I32LE(0); data.I64LE(2L); // m_Texture
            data.F32LE(1f); data.F32LE(1f); // m_Scale
            data.F32LE(0f); data.F32LE(0f); // m_Offset
            data.U32LE(0u); // m_Floats
            data.U32LE(1u); // m_Colors
            data.StringLE("_Color");
            data.F32LE(1f); data.F32LE(1f); data.F32LE(1f); data.F32LE(1f);

            data.Pad(8); // Object 4: Font (pathID = 4, typeIndex = 3)
            data.StringLE(fontName);
            data.F32LE(lineSpacing); // m_LineSpacing
            data.I32LE(0); data.I64LE(3L); // m_DefaultMaterial
            data.F32LE(fontSize); // m_FontSize
            data.I32LE(0); data.I64LE(2L); // m_Texture
            data.I32LE(0); // m_AsciiStartOffset
            data.F32LE(1f); // m_Tracking
            data.I32LE(0); // m_CharacterSpacing
            data.I32LE(1); // m_CharacterPadding
            data.I32LE(-2); // m_ConvertCase = -2 (Dynamic)
            data.U32LE(0u); // m_CharacterRects
            data.U32LE(0u); // m_KerningValues
            data.F32LE(0.1f); // m_PixelScale
            data.I32LE(fontBytes.Length); // m_FontData
            data.Bytes(fontBytes);
            data.Pad(4);
            data.F32LE(ascent); // m_Ascent
            data.F32LE(descent); // m_Descent
            data.U32LE(0u); // m_DefaultStyle
            data.U32LE(hasFamilyName ? 1u : 0u); // m_FontNames
            if (hasFamilyName)
                data.StringLE(primaryFamilyName);
            data.U32LE(0u); // m_FallbackFonts
            data.I32LE(0); // m_FontRenderingMode
            data.U8(0); // m_UseLegacyBoundsCalculation
            data.U8(1); // m_ShouldRoundAdvanceValue
            if (data.RelativePosition != dataBlobSize)
                return null;

            // ---- 5. 写入 SerializedFile v21 头与元数据（小端） ----
            var sfHeader = new BundleCursor(bundle, sfStart);
            sfHeader.U32BE((uint)metaSize);
            sfHeader.U32BE((uint)sfSize);
            sfHeader.U32BE(21u);
            sfHeader.U32BE((uint)dataOffset);
            sfHeader.U8(0); sfHeader.U8(0); sfHeader.U8(0); sfHeader.U8(0);
            if (sfHeader.RelativePosition != 20)
                return null;

            var meta = new BundleCursor(bundle, sfStart + 20);
            meta.CString(engineVersion);
            meta.I32LE(19); // targetPlatform = Win64
            meta.U8(0); // enableTypeTree = false
            meta.I32LE(4); // types count
            meta.I32LE(142); meta.U8(0); meta.I16LE(-1); meta.HexBytes("97da5f4688e45a57c8b42d4f42497297");
            meta.I32LE(28);  meta.U8(0); meta.I16LE(-1); meta.HexBytes("512dc6156c2d621c9f03b4db6490f569");
            meta.I32LE(21);  meta.U8(0); meta.I16LE(-1); meta.HexBytes("d871346d990bbc294d02f4c366bf1b6d");
            meta.I32LE(128); meta.U8(0); meta.I16LE(-1); meta.HexBytes("6a15532222689268bc8a148f4e84e7ab");
            meta.I32LE(4); // objects count
            for (int i = 0; i < 4; i++)
            {
                meta.Pad(4);
                meta.I64LE(i + 1L); // pathID
                meta.U32LE((uint)objStarts[i]); // byteStart (相对 dataOffset，8 字节对齐)
                meta.U32LE((uint)objSizes[i]); // byteSize
                meta.I32LE(i); // typeIndex
            }
            meta.I32LE(0); // scriptTypes count
            meta.I32LE(1); // externals count
            meta.U8(0); // tempEmpty = ""
            meta.HexBytes("00000000000000000e00000000000000"); // guid
            meta.I32LE(0); // type
            meta.CString("Library/unity default resources");
            meta.I32LE(0); // refTypes count
            meta.U8(0); // userInformation = ""
            if (meta.RelativePosition != metaSize)
                return null;

            // ---- 6. 写入 UnityFS v6 头与 blocksInfo（大端） ----
            var fs = new BundleCursor(bundle, 0);
            fs.CString("UnityFS");
            fs.U32BE(6u);
            fs.CString("5.x.x");
            fs.CString(engineVersion);
            fs.I64BE(totalBundleSize);
            fs.U32BE((uint)blocksInfoLen); // compressedBlocksInfoSize
            fs.U32BE((uint)blocksInfoLen); // uncompressedBlocksInfoSize
            fs.U32BE(0x40u); // flags: BlocksAndDirectoryInfoCombined
            if (fs.RelativePosition != headerSize)
                return null;

            var blocksInfo = new BundleCursor(bundle, headerSize);
            for (int i = 0; i < 16; i++)
                blocksInfo.U8(0); // uncompressedDataHash
            blocksInfo.I32BE(1); // blocksCount
            blocksInfo.U32BE((uint)sfSize); // uncompSize
            blocksInfo.U32BE((uint)sfSize); // compSize
            blocksInfo.U16BE(0x0040); // flags: uncompressed
            blocksInfo.I32BE(1); // nodesCount
            blocksInfo.I64BE(0L); // offset
            blocksInfo.I64BE(sfSize); // size
            blocksInfo.U32BE(4u); // flags
            blocksInfo.CString(cabName);
            if (blocksInfo.RelativePosition != blocksInfoLen)
                return null;

            return bundle;
        }

        private static int ReadStreamExact(Stream stream, byte[] buffer, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = stream.Read(buffer, total, count - total);
                if (n <= 0)
                    break;
                total += n;
            }
            return total;
        }

        private static string DecodeTTFNameString(byte[] data, int offset, int length, int platformId)
        {
            if (data == null || length <= 0 || offset < 0 || offset + length > data.Length)
                return string.Empty;

            var sb = new StringBuilder(length);
            if (platformId == 1)
            {
                // Mac Roman：按 ASCII / Latin1 单字节解码。
                for (int i = 0; i < length; i++)
                {
                    byte b = data[offset + i];
                    if (b == 0)
                        break;
                    sb.Append((char)b);
                }
            }
            else
            {
                // Windows / Unicode：UTF-16BE。
                int charCount = length / 2;
                for (int i = 0; i < charCount; i++)
                {
                    int hi = data[offset + i * 2];
                    int lo = data[offset + i * 2 + 1];
                    char ch = (char)((hi << 8) | lo);
                    if (ch == '\0')
                        break;
                    sb.Append(ch);
                }
            }

            return sb.ToString().Trim();
        }

        /// <summary>
        /// 纯托管解析 OpenType / TrueType `name` 表，提取 Family(1) / Typographic Family(16) / Full Name(4)。
        /// 兼容单字体 TTF/OTF 与 ttcf TTC 集合；任何格式异常都安全降级，不抛未捕获异常。
        /// 优先级：Windows/Unicode 英文(0x0409) > Windows/Unicode 其他语言 > Mac Roman(1/0)。
        /// </summary>
        private static List<string> ReadTTFFamilyNames(string ttfPath)
        {
            var result = new List<string>();
            if (string.IsNullOrEmpty(ttfPath))
                return result;

            try
            {
                if (!File.Exists(ttfPath))
                    return result;

                using (var fs = new FileStream(ttfPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 12)
                        return result;

                    var header = new byte[12];
                    if (ReadStreamExact(fs, header, 12) < 12)
                        return result;

                    var fontOffsets = new List<uint>();
                    if (header[0] == (byte)'t' && header[1] == (byte)'t' && header[2] == (byte)'c' && header[3] == (byte)'f')
                    {
                        // ttcf: tag(4) + version(4) + numFonts(4) + offsets[numFonts]
                        uint numFonts = ReadUInt32BE(header, 8);
                        if (numFonts > 64)
                            numFonts = 64;

                        var offsetBuf = new byte[4];
                        for (uint i = 0; i < numFonts; i++)
                        {
                            if (ReadStreamExact(fs, offsetBuf, 4) < 4)
                                break;
                            fontOffsets.Add(ReadUInt32BE(offsetBuf, 0));
                        }
                    }
                    else
                    {
                        fontOffsets.Add(0);
                    }

                    foreach (uint fontOffset in fontOffsets)
                    {
                        try
                        {
                            if ((ulong)fontOffset + 12UL > (ulong)fs.Length)
                                continue;

                            fs.Position = fontOffset;
                            var sfntHeader = new byte[12];
                            if (ReadStreamExact(fs, sfntHeader, 12) < 12)
                                continue;

                            int numTables = ReadUInt16BE(sfntHeader, 4);
                            if (numTables <= 0 || numTables > 256)
                                continue;

                            var tableDir = new byte[numTables * 16];
                            if (ReadStreamExact(fs, tableDir, tableDir.Length) < tableDir.Length)
                                continue;

                            long nameTableOffset = -1;
                            long nameTableLength = 0;
                            for (int t = 0; t < numTables; t++)
                            {
                                int basePos = t * 16;
                                if (tableDir[basePos] == (byte)'n' && tableDir[basePos + 1] == (byte)'a'
                                    && tableDir[basePos + 2] == (byte)'m' && tableDir[basePos + 3] == (byte)'e')
                                {
                                    uint off = ReadUInt32BE(tableDir, basePos + 8);
                                    uint len = ReadUInt32BE(tableDir, basePos + 12);
                                    if (len > 0 && (ulong)off + (ulong)len <= (ulong)fs.Length)
                                    {
                                        nameTableOffset = off;
                                        nameTableLength = len;
                                    }
                                    break;
                                }
                            }

                            if (nameTableOffset < 0 || nameTableLength < 6)
                                continue;

                            // 限制单表读取上限，避免损坏文件导致大内存分配。
                            const int MaxNameTableBytes = 4 * 1024 * 1024;
                            if (nameTableLength > MaxNameTableBytes)
                                nameTableLength = MaxNameTableBytes;

                            var nameTable = new byte[(int)nameTableLength];
                            fs.Position = nameTableOffset;
                            int read = ReadStreamExact(fs, nameTable, nameTable.Length);
                            if (read < 6)
                                continue;

                            int count = ReadUInt16BE(nameTable, 2);
                            int stringOffset = ReadUInt16BE(nameTable, 4);
                            if (count <= 0 || 6 + count * 12 > read)
                                continue;

                            int[] nameIdOrder = { 1, 16, 4 };
                            for (int priority = 0; priority < 3; priority++)
                            {
                                for (int nIdx = 0; nIdx < nameIdOrder.Length; nIdx++)
                                {
                                    int targetNameId = nameIdOrder[nIdx];
                                    for (int r = 0; r < count; r++)
                                    {
                                        int rec = 6 + r * 12;
                                        int platformId = ReadUInt16BE(nameTable, rec);
                                        int encodingId = ReadUInt16BE(nameTable, rec + 2);
                                        int languageId = ReadUInt16BE(nameTable, rec + 4);
                                        int nameId = ReadUInt16BE(nameTable, rec + 6);
                                        int length = ReadUInt16BE(nameTable, rec + 8);
                                        int strOffset = ReadUInt16BE(nameTable, rec + 10);

                                        if (nameId != targetNameId || length <= 0)
                                            continue;

                                        bool match;
                                        if (priority == 0)
                                            match = (platformId == 3 || platformId == 0) && languageId == 0x0409;
                                        else if (priority == 1)
                                            match = (platformId == 3 || platformId == 0) && languageId != 0x0409;
                                        else
                                            match = platformId == 1 && encodingId == 0;

                                        if (!match)
                                            continue;

                                        int absOffset = stringOffset + strOffset;
                                        if (absOffset < 0 || absOffset + length > read)
                                            continue;

                                        string decoded = DecodeTTFNameString(nameTable, absOffset, length, platformId);
                                        if (!string.IsNullOrWhiteSpace(decoded))
                                            AddCandidate(result, decoded);
                                    }
                                }
                            }
                        }
                        catch
                        {
                            // 单个字体解析失败不影响集合内其他字体。
                        }
                    }
                }
            }
            catch
            {
                // 安全降级：返回已解析到的名称或空列表。
            }

            return result;
        }

        private static void DestroyEmbeddedFontObject(Font font)
        {
            if (font == null)
                return;
            try
            {
                Material mat = font.material;
                Texture tex = mat != null ? mat.mainTexture : null;
                if (tex != null)
                    UnityEngine.Object.Destroy(tex);
                if (mat != null)
                    UnityEngine.Object.Destroy(mat);
                UnityEngine.Object.Destroy(font);
            }
            catch
            {
                // 销毁失败不应影响上层回退流程。
            }
        }

        /// <summary>
        /// 在内存中把外部单字体 TTF/OTF 字节封装为 UnityFS AssetBundle，加载出真正的 dynamic Font，
        /// 使 Legacy UI.Text 无需向系统安装字体即可渲染任意外部字体。
        /// 仅 UnityEngine.AssetBundle 通过反射调用，零新增程序集依赖。
        /// </summary>
        private Font CreateEmbeddedDynamicUIFontFromTTF(string ttfPath, string fontName, List<string> ttfFamilyNames)
        {
            try
            {
                byte[] fontBytes = File.ReadAllBytes(ttfPath);
                if (fontBytes.Length < 12)
                    return null;

                // ttcf (TTC 集合) 不支持单字体动态序列化，交由 OS 字体兜底路径处理。
                if (fontBytes[0] == (byte)'t' && fontBytes[1] == (byte)'t'
                    && fontBytes[2] == (byte)'c' && fontBytes[3] == (byte)'f')
                    return null;

                const float fontSize = 16f;
                float ascent = 14f;
                float descent = -3f;
                float lineSpacing = 20f;

                int unitsPerEm, ascender, descender, lineGap;
                if (TryReadTTFHheaMetrics(fontBytes, out unitsPerEm, out ascender, out descender, out lineGap))
                {
                    ascent = (float)ascender * fontSize / unitsPerEm;
                    descent = (float)descender * fontSize / unitsPerEm;
                    lineSpacing = (float)(ascender - descender + lineGap) * fontSize / unitsPerEm;
                }

                string primaryFamilyName = null;
                if (ttfFamilyNames != null)
                {
                    foreach (string candidate in ttfFamilyNames)
                    {
                        if (!string.IsNullOrWhiteSpace(candidate))
                        {
                            primaryFamilyName = candidate;
                            break;
                        }
                    }
                }
                if (string.IsNullOrWhiteSpace(primaryFamilyName))
                    primaryFamilyName = fontName;

                string guid = Guid.NewGuid().ToString("N");
                string cabName = "CAB-" + guid;
                string bundleName = "ttfloader_font_" + guid.Substring(0, 8);
                const string assetPath = "assets/ttfloader/dynamicfont.ttf";

                string engineVersion;
                try
                {
                    engineVersion = Application.unityVersion;
                }
                catch
                {
                    engineVersion = null;
                }
                if (string.IsNullOrEmpty(engineVersion))
                    engineVersion = "2019.4.9f1";

                byte[] bundleBytes = BuildEmbeddedDynamicFontBundle(
                    fontBytes, fontName, primaryFamilyName,
                    fontSize, lineSpacing, ascent, descent,
                    cabName, bundleName, assetPath, engineVersion);
                if (bundleBytes == null)
                    return null;

                Type assetBundleType = Type.GetType("UnityEngine.AssetBundle, UnityEngine.AssetBundleModule");
                if (assetBundleType == null)
                {
                    foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        assetBundleType = asm.GetType("UnityEngine.AssetBundle", false);
                        if (assetBundleType != null)
                            break;
                    }
                }
                if (assetBundleType == null)
                {
                    Logger.LogWarning("Embedded dynamic font: UnityEngine.AssetBundle type not found via reflection.");
                    return null;
                }

                MethodInfo loadFromMemory = assetBundleType.GetMethod("LoadFromMemory", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(byte[]) }, null);
                MethodInfo loadAsset = assetBundleType.GetMethod("LoadAsset", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(string), typeof(Type) }, null);
                MethodInfo unload = assetBundleType.GetMethod("Unload", BindingFlags.Public | BindingFlags.Instance, null, new Type[] { typeof(bool) }, null);
                if (loadFromMemory == null || loadAsset == null || unload == null)
                {
                    Logger.LogWarning("Embedded dynamic font: required UnityEngine.AssetBundle methods not found via reflection.");
                    return null;
                }

                object bundle = null;
                Font font = null;
                try
                {
                    bundle = loadFromMemory.Invoke(null, new object[] { bundleBytes });
                    if (bundle == null)
                    {
                        Logger.LogWarning("Embedded dynamic font: AssetBundle.LoadFromMemory returned null.");
                        return null;
                    }

                    font = loadAsset.Invoke(bundle, new object[] { assetPath, typeof(Font) }) as Font;
                    if (font != null)
                    {
                        Material mat = font.material;
                        if (mat != null && (mat.shader == null || mat.shader.name == "Hidden/InternalErrorShader"))
                        {
                            Shader textShader = Shader.Find("GUI/Text Shader");
                            if (textShader != null)
                                mat.shader = textShader;
                        }

                        const HideFlags keepFlags = HideFlags.DontUnloadUnusedAsset;
                        font.hideFlags |= keepFlags;
                        if (mat != null)
                        {
                            mat.hideFlags |= keepFlags;
                            if (mat.mainTexture != null)
                                mat.mainTexture.hideFlags |= keepFlags;
                        }
                    }
                }
                finally
                {
                    if (bundle != null)
                    {
                        try
                        {
                            unload.Invoke(bundle, new object[] { false });
                        }
                        catch (Exception ex)
                        {
                            Logger.LogDebug($"Embedded dynamic font: AssetBundle.Unload(false) failed (non-fatal): {ex.Message}");
                        }
                    }
                }

                if (font == null || !font.dynamic)
                {
                    Logger.LogWarning("Embedded dynamic font: loaded Font is null or non-dynamic.");
                    DestroyEmbeddedFontObject(font);
                    return null;
                }

                try
                {
                    font.RequestCharactersInTexture("A0", 16, (textrender::UnityEngine.FontStyle)0);
                    Material mat = font.material;
                    if (mat == null || mat.mainTexture == null)
                    {
                        Logger.LogWarning("Embedded dynamic font: font material or main texture is unavailable.");
                        DestroyEmbeddedFontObject(font);
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Embedded dynamic font: glyph bootstrap failed: {ex.Message}");
                    DestroyEmbeddedFontObject(font);
                    return null;
                }

                font.name = fontName;
                dynamicFontFromOS = false;
                dynamicFontIsEmbedded = true;
                dynamicFontLineHeightRatio = (font.fontSize > 0 && font.lineHeight > 0)
                    ? ((float)font.lineHeight / (float)font.fontSize)
                    : (lineSpacing / fontSize);
                Logger.LogInfo(
                    $"Embedded dynamic UI.Text font loaded without installing system fonts: name={fontName}, " +
                    $"family={primaryFamilyName}, size={fontSize}, lineSpacing={lineSpacing}, " +
                    $"ascent={ascent}, descent={descent}, lineHeightRatio={dynamicFontLineHeightRatio}");
                return font;
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"Embedded dynamic UI.Text font failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 从任意外部 TTF 创建真正的 Unity Dynamic Font，仅供 UnityEngine.UI.Text 使用。
        /// 第一优先：内存 AssetBundle 直接封装字体字节（免装系统字体）；
        /// 回退路径：解析 TTF `name` 表读取 Family / Typographic Family / Full Name，
        /// 临时注册字体并仅在 Font.GetOSInstalledFontNames() 真实存在的名称中匹配，
        /// 绝不把未安装名称传给 CreateDynamicFontFromOSFont，避免 Unity 2019 静默返回幽灵回退字体。
        /// </summary>
        private Font CreateDynamicUIFontFromTTF(string ttfPath, string fontName)
        {
            string familyName = ReadFontFamilyName(ttfPath);
            List<string> ttfFamilyNames = ReadTTFFamilyNames(ttfPath);
            string readableFileName = MakeReadableFileName(fontName);
            string strippedFileName = StripGenericStyleSuffixes(fontName);

            Font embeddedFont = CreateEmbeddedDynamicUIFontFromTTF(ttfPath, fontName, ttfFamilyNames);
            if (embeddedFont != null)
                return embeddedFont;

            // 记录注册前 Unity 已经能看到的字体，用于注册后自动识别“新出现的字体名”。
            HashSet<string> beforeRegistration = GetOSFontNamesSafe();

            RegisterFontForDynamicUI(ttfPath);

            var rawCandidates = new List<string>();
            if (ttfFamilyNames != null)
            {
                foreach (string ttfName in ttfFamilyNames)
                    AddCandidate(rawCandidates, ttfName);
            }
            AddCandidate(rawCandidates, familyName);
            AddCandidate(rawCandidates, readableFileName);
            AddCandidate(rawCandidates, strippedFileName);
            AddCandidate(rawCandidates, fontName);

            string[] installed = null;
            try
            {
                installed = Font.GetOSInstalledFontNames();
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"GetOSInstalledFontNames failed (non-fatal): {ex.Message}");
            }

            // 严格校验门禁：只有真实存在于 installed 中的原始字符串才允许进入 CreateDynamicFontFromOSFont。
            var matchedOSCandidates = new List<string>();
            var installedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (installed != null)
            {
                foreach (string osName in installed)
                {
                    if (string.IsNullOrWhiteSpace(osName))
                        continue;
                    if (!installedMap.ContainsKey(osName))
                        installedMap[osName] = osName;

                    // 1) 注册后新出现的名称优先级最高，通常就是当前 TTF 在 Unity/Windows 中的真实名称。
                    if (!beforeRegistration.Contains(osName))
                        AddCandidate(matchedOSCandidates, osName);
                }

                // 2) rawCandidates 在真实已安装列表中的精确匹配（忽略大小写），统一使用 OS 原始字符串。
                foreach (string cand in rawCandidates)
                {
                    if (string.IsNullOrEmpty(cand))
                        continue;
                    string osName;
                    if (installedMap.TryGetValue(cand, out osName))
                        AddCandidate(matchedOSCandidates, osName);
                }

                // 3) 对 TTF 内部 family name / 文件名等有效候选做通用模糊匹配。
                var fuzzyCandidates = new List<string>();
                if (ttfFamilyNames != null)
                {
                    foreach (string ttfName in ttfFamilyNames)
                        AddCandidate(fuzzyCandidates, ttfName);
                }
                AddCandidate(fuzzyCandidates, familyName);

                foreach (string osName in installed)
                {
                    if (string.IsNullOrWhiteSpace(osName))
                        continue;
                    for (int i = 0; i < fuzzyCandidates.Count; i++)
                    {
                        if (GenericNameMatches(osName, fuzzyCandidates[i], fontName, strippedFileName))
                        {
                            AddCandidate(matchedOSCandidates, osName);
                            break;
                        }
                    }
                }
            }

            Logger.LogInfo($"Dynamic UI.Text matched OS candidates: {matchedOSCandidates.Count} (raw candidates: {rawCandidates.Count})");

            foreach (string osName in matchedOSCandidates)
            {
                try
                {
                    Font font = Font.CreateDynamicFontFromOSFont(osName, 16);
                    if (font != null && font.dynamic)
                    {
                        font.name = osName;
                        dynamicFontFromOS = true;
                        dynamicFontIsEmbedded = false;
                        dynamicFontLineHeightRatio = (font.fontSize > 0 && font.lineHeight > 0)
                            ? ((float)font.lineHeight / (float)font.fontSize)
                            : 0f;
                        Logger.LogInfo($"Successfully created Dynamic UI.Text font: {osName}");
                        return font;
                    }

                    if (font != null)
                    {
                        Logger.LogWarning($"Unity returned a non-dynamic UI font for candidate: {osName}");
                        UnityEngine.Object.Destroy(font);
                    }
                }
                catch (Exception ex)
                {
                    Logger.LogDebug($"Dynamic UI font candidate failed [{osName}]: {ex.Message}");
                }
            }

            // 没有任何真实 OS 字体匹配成功：清理临时 GDI 注册，避免留下无效注册。
            UnregisterDynamicUIFont();

            if (!loggedUISkippedDynamicFontWarning)
            {
                loggedUISkippedDynamicFontWarning = true;
                Logger.LogWarning(
                    "Unity 2019 的 UI.Text 仅索引系统字体目录 C:\\Windows\\Fonts 中为所有用户安装的字体；当前 TTF 未出现在 " +
                    "Font.GetOSInstalledFontNames() 中，已跳过 UI.Text 字体替换以避免静默回退到 Arial。" +
                    "TMP 字体替换与 UI.Text BestFit 安全保护仍保持生效。");
            }

            return null;
        }

        private static bool IsIgnorableControlCharacter(char ch)
        {
            return ch == '\r' || ch == '\n' || ch == '\t' || ch == '\0';
        }

        private static string DescribeCodePoint(int codePoint)
        {
            string category = string.Empty;
            if (codePoint >= 0xE000 && codePoint <= 0xF8FF)
                category = " (Private Use Area)";
            else if (codePoint >= 0xF0000 && codePoint <= 0xFFFFD)
                category = " (Supplementary Private Use Area-A)";
            else if (codePoint >= 0x100000 && codePoint <= 0x10FFFD)
                category = " (Supplementary Private Use Area-B)";

            string display;
            try
            {
                display = char.ConvertFromUtf32(codePoint);
                if (string.IsNullOrWhiteSpace(display) || char.IsControl(display, 0))
                    display = "<non-printing>";
            }
            catch
            {
                display = "<invalid>";
            }

            return $"U+{codePoint:X4} '{display}'{category}";
        }

        /// <summary>
        /// 检查当前 UI.Text 的实际文本是否能被自定义 Dynamic Font 完整渲染。
        /// Legacy UI.Text 没有任意 Unity Font 的逐字符 fallback，因此只要缺一个 glyph，
        /// 就保留该 Text 原来的游戏字体。这样不会把特殊图标/PUA 字符画成方框。
        /// </summary>
        private bool CanDynamicUIFontRender(UnityEngine.UI.Text text, out List<int> unsupportedCodePoints)
        {
            unsupportedCodePoints = null;

            if (dynamicFont == null || !dynamicFont.dynamic || text == null)
                return false;

            string value = text.text;
            if (string.IsNullOrEmpty(value))
                return true;

            // 先请求当前字符串的 glyph，确保 Dynamic Font 的纹理已尝试生成。
            try
            {
                int size = Math.Max(1, text.fontSize);
                dynamicFont.RequestCharactersInTexture(value, size, text.fontStyle);
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"RequestCharactersInTexture failed (non-fatal): {ex.Message}");
            }

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                if (IsIgnorableControlCharacter(ch))
                    continue;

                int codePoint;
                if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    codePoint = char.ConvertToUtf32(ch, value[i + 1]);
                    // Unity 2019 Legacy Font.HasCharacter 只接受 char；补充平面字符无法可靠检查，
                    // 因而安全地视为需要原字体 fallback。
                    i++;
                }
                else
                {
                    codePoint = ch;
                    try
                    {
                        if (dynamicFont.HasCharacter(ch))
                            continue;
                    }
                    catch
                    {
                        // HasCharacter 本身异常时同样走安全 fallback。
                    }
                }

                if (unsupportedCodePoints == null)
                    unsupportedCodePoints = new List<int>();
                if (!unsupportedCodePoints.Contains(codePoint))
                    unsupportedCodePoints.Add(codePoint);
            }

            return unsupportedCodePoints == null || unsupportedCodePoints.Count == 0;
        }

        private void LogUnsupportedUICodePoints(List<int> unsupportedCodePoints)
        {
            if (unsupportedCodePoints == null)
                return;

            foreach (int codePoint in unsupportedCodePoints)
            {
                if (loggedUnsupportedUICodePoints.Add(codePoint))
                {
                    Logger.LogWarning(
                        $"Custom UI.Text font does not contain glyph {DescribeCodePoint(codePoint)}. " +
                        "Affected UI.Text components will keep their original game font.");
                }
            }
        }

        private static bool IsLeftAligned(TextAnchor anchor)
        {
            return anchor == TextAnchor.UpperLeft || anchor == TextAnchor.MiddleLeft || anchor == TextAnchor.LowerLeft;
        }

        private static bool IsCenterAligned(TextAnchor anchor)
        {
            return anchor == TextAnchor.UpperCenter || anchor == TextAnchor.MiddleCenter || anchor == TextAnchor.LowerCenter;
        }

        private static bool IsTopAligned(TextAnchor anchor)
        {
            return anchor == TextAnchor.UpperLeft || anchor == TextAnchor.UpperCenter || anchor == TextAnchor.UpperRight;
        }

        private static bool IsMiddleAligned(TextAnchor anchor)
        {
            return anchor == TextAnchor.MiddleLeft || anchor == TextAnchor.MiddleCenter || anchor == TextAnchor.MiddleRight;
        }

        private bool DynamicFontHasCharacter(char ch)
        {
            if (IsIgnorableControlCharacter(ch))
                return true;

            try
            {
                return dynamicFont != null && dynamicFont.HasCharacter(ch);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 如果原 UI 字体本身是 OS Dynamic Font，则优先让 Unity 原生做逐字符 fallback。
        /// CreateDynamicFontFromOSFont(string[]) 会按顺序尝试字体名称，这种方式对换行、BestFit、
        /// 富文本等都最稳。只有游戏内嵌 Font 无法进入 OS 字体链时，才进入下面的 run 拆分方案。
        /// </summary>
        private Font TryGetCompositeDynamicUIFont(Font originalFont)
        {
            // 内存 AssetBundle 加载的 dynamicFont 并未注册到 C:\Windows\Fonts，
            // 绝不能把它的名称传给 CreateDynamicFontFromOSFont（会静默回退 Arial）。
            if (!dynamicFontFromOS)
                return null;

            if (dynamicFont == null || !dynamicFont.dynamic || originalFont == null)
                return null;

            int originalId = originalFont.GetInstanceID();
            Font cached;
            if (compositeUIFontByOriginalFontId.TryGetValue(originalId, out cached))
                return cached;

            try
            {
                var names = new List<string>();
                if (!string.IsNullOrWhiteSpace(dynamicFont.name))
                    AddCandidate(names, dynamicFont.name);

                string[] originalNames = originalFont.fontNames;
                if (originalNames != null)
                {
                    foreach (string name in originalNames)
                        AddCandidate(names, name);
                }

                // 如果原 Font 没有可供 OS 查询的字体名，则无法建立 Unity 原生 fallback 链。
                if (names.Count <= 1)
                {
                    compositeUIFontByOriginalFontId[originalId] = null;
                    return null;
                }

                Font composite = Font.CreateDynamicFontFromOSFont(names.ToArray(), 16);
                if (composite != null && composite.dynamic)
                {
                    composite.name = dynamicFont.name + " + game fallback";
                    compositeUIFontByOriginalFontId[originalId] = composite;
                    Logger.LogDebug($"Created native UI.Text font fallback chain with {names.Count} font names.");
                    return composite;
                }

                if (composite != null)
                    UnityEngine.Object.Destroy(composite);
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"Native UI.Text fallback chain unavailable (non-fatal): {ex.Message}");
            }

            compositeUIFontByOriginalFontId[originalId] = null;
            return null;
        }

        private static bool IsSimpleSingleLineText(UnityEngine.UI.Text text)
        {
            if (text == null)
                return false;

            string value = text.text ?? string.Empty;
            if (value.IndexOf('\n') >= 0 || value.IndexOf('\r') >= 0)
                return false;

            // Legacy rich text 标签会改变“字符串索引 -> 可见 glyph”的关系。
            // 为保证不破坏布局，疑似富文本时仍使用整条 fallback。
            if (text.supportRichText && value.IndexOf('<') >= 0 && value.IndexOf('>') >= 0)
                return false;

            return true;
        }

        private List<UIFontRun> BuildUIFontRuns(string value, Font originalFont)
        {
            var runs = new List<UIFontRun>();
            if (string.IsNullOrEmpty(value))
                return runs;

            var current = new StringBuilder();
            bool? currentFallback = null;

            Action flush = () =>
            {
                if (current.Length == 0 || currentFallback == null)
                    return;

                runs.Add(new UIFontRun
                {
                    Text = current.ToString(),
                    Font = currentFallback.Value ? originalFont : dynamicFont,
                    IsFallback = currentFallback.Value
                });
                current.Length = 0;
            };

            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                bool fallback;

                if (char.IsHighSurrogate(ch) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                {
                    // Unity 2019 Legacy Font.HasCharacter 不能可靠检查补充平面字符，安全地交给原字体。
                    fallback = true;
                    if (currentFallback != fallback)
                    {
                        flush();
                        currentFallback = fallback;
                    }
                    current.Append(ch);
                    current.Append(value[++i]);
                    continue;
                }

                fallback = !DynamicFontHasCharacter(ch);
                if (currentFallback != fallback)
                {
                    flush();
                    currentFallback = fallback;
                }
                current.Append(ch);
            }

            flush();
            return runs;
        }

        private float MeasureTextRun(UnityEngine.UI.Text source, string value, Font runFont, int fontSize, out float height)
        {
            height = 0f;
            if (source == null || runFont == null || string.IsNullOrEmpty(value))
                return 0f;

            try
            {
                var generator = new TextGenerator();
                var settings = source.GetGenerationSettings(Vector2.zero);
                settings.font = runFont;
                settings.fontSize = Math.Max(1, fontSize);
                settings.resizeTextForBestFit = false;
                settings.textAnchor = TextAnchor.UpperLeft;
                settings.horizontalOverflow = HorizontalWrapMode.Overflow;
                settings.verticalOverflow = VerticalWrapMode.Overflow;
                settings.richText = false;

                float ppu = Math.Max(0.0001f, source.pixelsPerUnit);
                float width = generator.GetPreferredWidth(value, settings) / ppu;
                height = generator.GetPreferredHeight(value, settings) / ppu;
                return width;
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"Unable to measure mixed UI.Text run (non-fatal): {ex.Message}");
                height = Math.Max(1, fontSize);
                return value.Length * Math.Max(1, fontSize);
            }
        }

        private void CopyLegacyTextEffects(UnityEngine.UI.Text source, UnityEngine.UI.Text target)
        {
            if (source == null || target == null)
                return;

            try
            {
                var effects = source.GetComponents<UnityEngine.UI.Shadow>();
                foreach (var effect in effects)
                {
                    if (effect == null)
                        continue;

                    UnityEngine.UI.Shadow copy;
                    if (effect is UnityEngine.UI.Outline)
                        copy = target.gameObject.AddComponent<UnityEngine.UI.Outline>();
                    else
                        copy = target.gameObject.AddComponent<UnityEngine.UI.Shadow>();

                    copy.effectColor = effect.effectColor;
                    copy.effectDistance = effect.effectDistance;
                    copy.useGraphicAlpha = effect.useGraphicAlpha;
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"Unable to copy UI.Text effects (non-fatal): {ex.Message}");
            }
        }

        private void DestroyMixedUIState(int id, bool restoreRendererAlpha)
        {
            MixedUITextState state;
            if (!mixedUIStates.TryGetValue(id, out state))
                return;

            if (state != null)
            {
                if (restoreRendererAlpha && state.Source != null)
                    state.Source.color = state.SourceColor;

                if (state.OverlayRoot != null)
                    UnityEngine.Object.Destroy(state.OverlayRoot);
            }

            mixedUIStates.Remove(id);
        }

        private bool TryApplyMixedUIFontRuns(UnityEngine.UI.Text source, Font originalFont, List<int> unsupportedCodePoints)
        {
            if (source == null || originalFont == null || dynamicFont == null)
                return false;
            if (!IsSimpleSingleLineText(source))
                return false;

            string value = source.text;
            if (string.IsNullOrEmpty(value))
                return false;

            var runs = BuildUIFontRuns(value, originalFont);
            bool hasCustom = false;
            bool hasFallback = false;
            foreach (var run in runs)
            {
                if (run.IsFallback) hasFallback = true;
                else hasCustom = true;
            }

            if (!hasCustom || !hasFallback)
                return false;

            int id = source.GetInstanceID();
            DestroyMixedUIState(id, true);

            var state = new MixedUITextState
            {
                Source = source,
                OriginalFont = originalFont,
                SourceColor = source.color,
                LastText = value
            };

            var root = new GameObject("__TTFLoader_MixedFontRuns", typeof(RectTransform));
            state.OverlayRoot = root;
            var rootRect = (RectTransform)root.transform;
            rootRect.SetParent(source.rectTransform, false);
            rootRect.anchorMin = Vector2.zero;
            rootRect.anchorMax = Vector2.one;
            rootRect.offsetMin = Vector2.zero;
            rootRect.offsetMax = Vector2.zero;
            rootRect.pivot = source.rectTransform.pivot;

            int effectiveFontSize = Math.Max(1, source.fontSize);
            try
            {
                if (source.resizeTextForBestFit && source.cachedTextGenerator != null && source.cachedTextGenerator.fontSizeUsedForBestFit > 0)
                    effectiveFontSize = source.cachedTextGenerator.fontSizeUsedForBestFit;
            }
            catch
            {
                // 部分 Unity 2019 构建在 generator 尚未 populate 时可能取不到，使用配置字号即可。
            }

            var widths = new List<float>(runs.Count);
            var heights = new List<float>(runs.Count);
            float totalWidth = 0f;
            float maxHeight = 0f;
            foreach (var run in runs)
            {
                float runHeight;
                float width = MeasureTextRun(source, run.Text, run.Font, effectiveFontSize, out runHeight);
                widths.Add(width);
                heights.Add(runHeight);
                totalWidth += width;
                if (runHeight > maxHeight)
                    maxHeight = runHeight;
            }

            Rect rect = source.rectTransform.rect;
            float startX;
            if (IsLeftAligned(source.alignment))
                startX = 0f;
            else if (IsCenterAligned(source.alignment))
                startX = Math.Max(0f, (rect.width - totalWidth) * 0.5f);
            else
                startX = Math.Max(0f, rect.width - totalWidth);

            float topOffset;
            if (IsTopAligned(source.alignment))
                topOffset = 0f;
            else if (IsMiddleAligned(source.alignment))
                topOffset = Math.Max(0f, (rect.height - maxHeight) * 0.5f);
            else
                topOffset = Math.Max(0f, rect.height - maxHeight);

            float cursor = startX;
            for (int i = 0; i < runs.Count; i++)
            {
                UIFontRun run = runs[i];
                var go = new GameObject(run.IsFallback ? "FallbackGlyphRun" : "CustomFontRun", typeof(RectTransform));
                var rt = (RectTransform)go.transform;
                rt.SetParent(rootRect, false);
                rt.anchorMin = new Vector2(0f, 1f);
                rt.anchorMax = new Vector2(0f, 1f);
                rt.pivot = new Vector2(0f, 1f);
                rt.anchoredPosition = new Vector2(cursor, -topOffset);
                rt.sizeDelta = new Vector2(Math.Max(1f, widths[i] + 2f), Math.Max(rect.height, maxHeight + 2f));

                var child = go.AddComponent<UnityEngine.UI.Text>();
                child.font = run.Font;
                child.text = run.Text;
                child.fontSize = effectiveFontSize;
                child.fontStyle = source.fontStyle;
                child.lineSpacing = source.lineSpacing;
                child.supportRichText = false;
                child.alignment = TextAnchor.UpperLeft;
                child.alignByGeometry = source.alignByGeometry;
                child.horizontalOverflow = HorizontalWrapMode.Overflow;
                child.verticalOverflow = VerticalWrapMode.Overflow;
                child.resizeTextForBestFit = false;
                child.color = state.SourceColor;
                child.material = source.material;
                child.raycastTarget = false;
                child.maskable = source.maskable;
                CopyLegacyTextEffects(source, child);

                cursor += widths[i];
            }

            Color hidden = state.SourceColor;
            hidden.a = 0f;
            source.color = hidden;

            mixedUIStates[id] = state;
            LogUnsupportedUICodePoints(unsupportedCodePoints);
            return true;
        }

        private void RestoreSourceFromMixedIfNeeded(UnityEngine.UI.Text source)
        {
            if (source == null)
                return;
            DestroyMixedUIState(source.GetInstanceID(), true);
        }

        /// <summary>
        /// 将 KKS 原始 TMP FontAsset 注册到 custom font 主 FontAsset 的 fallback 表。
        /// 自定义 TTF 负责主显示；自定义 TTF 没有的字符回退到 KKS 原字体。
        /// </summary>
        private void AddOriginalTMPFontAsFallback(TMP_FontAsset originalFont)
        {
            if (dynamicTMPFont == null || originalFont == null || originalFont == dynamicTMPFont)
                return;

            int id = originalFont.GetInstanceID();
            try
            {
                List<TMP_FontAsset> table = dynamicTMPFont.fallbackFontAssetTable;
                if (table == null)
                {
                    table = new List<TMP_FontAsset>();
                    dynamicTMPFont.fallbackFontAssetTable = table;
                }

                // 已经存在时也标记为已注册，避免后续重复检查。
                if (table.Contains(originalFont))
                {
                    registeredTMPFallbackInstanceIds.Add(id);
                    return;
                }

                table.Add(originalFont);
                registeredTMPFallbackInstanceIds.Add(id);

                Logger.LogInfo(
                    $"[TTFLoader {PLUGIN_VERSION}][TMP FALLBACK ADD] dynamic='{dynamicTMPFont.name}', " +
                    $"original='{originalFont.name}', count={table.Count}, registered=True");
            }
            catch (Exception ex)
            {
                registeredTMPFallbackInstanceIds.Remove(id);
                Logger.LogWarning(
                    $"[TTFLoader {PLUGIN_VERSION}][TMP FALLBACK ADD] failed for original='{originalFont.name}': {ex.Message}");
            }
        }

        /// <summary>
        /// 销毁并清空基于 custom FontAsset 材质母版创建的克隆材质缓存。
        /// </summary>
        private static void ClearCachedCustomTMPMaterials()
        {
            foreach (var pair in customTMPMaterialByOriginalId)
            {
                if (pair.Value != null)
                {
                    try { UnityEngine.Object.Destroy(pair.Value); } catch { }
                }
            }
            customTMPMaterialByOriginalId.Clear();
            ownedCustomTMPMaterialIds.Clear();
        }

        private static float GetMaterialFloatOrDefault(Material material, string propertyName, float defaultValue)
        {
            if (material == null || string.IsNullOrEmpty(propertyName))
                return defaultValue;

            try
            {
                if (material.HasProperty(propertyName))
                    return material.GetFloat(propertyName);
            }
            catch { }

            return defaultValue;
        }

        private static Color GetMaterialColorOrDefault(Material material, string propertyName, Color defaultValue)
        {
            if (material == null || string.IsNullOrEmpty(propertyName))
                return defaultValue;

            try
            {
                if (material.HasProperty(propertyName))
                    return material.GetColor(propertyName);
            }
            catch { }

            return defaultValue;
        }

        private static bool ColorDiffersFromWhite(Color color)
        {
            return Math.Abs(color.r - 1f) > 0.01f
                || Math.Abs(color.g - 1f) > 0.01f
                || Math.Abs(color.b - 1f) > 0.01f
                || Math.Abs(color.a - 1f) > 0.01f;
        }

        /// <summary>
        /// 返回自定义 TTF 对应的 TMP Material。
        /// 白色字面材质直接复用无描边 baseMat（保持普通菜单纯净清晰）；
        /// 仅当原材质包含自定义彩色 _FaceColor 时，以 baseMat 为母版克隆并安全迁移颜色与外描边参数，
        /// 绝不克隆 originalMaterial，确保 _MainTex / Shader / Atlas 尺寸与 Stencil/Mask 始终属于自定义动态字体。
        /// </summary>
        private Material GetOrCreateCustomTMPMaterial(Material originalMaterial)
        {
            EnsureDynamicTMPMaterialReady();

            if (dynamicTMPFont == null)
                return null;

            Material baseMat = dynamicTMPFont.material;
            if (runtimeTMPAtlas == null || baseMat == null)
                return baseMat;

            try
            {
                if (originalMaterial == null
                    || originalMaterial == baseMat
                    || ownedCustomTMPMaterialIds.Contains(originalMaterial.GetInstanceID()))
                {
                    return originalMaterial ?? baseMat;
                }

                Color origFaceColor = GetMaterialColorOrDefault(originalMaterial, "_FaceColor", Color.white);
                Color origOutlineColor = GetMaterialColorOrDefault(originalMaterial, "_OutlineColor", new Color(0f, 0f, 0f, 0f));
                float origOutlineWidth = GetMaterialFloatOrDefault(originalMaterial, "_OutlineWidth", 0f);
                float origOutlineSoftness = GetMaterialFloatOrDefault(originalMaterial, "_OutlineSoftness", 0f);
                float origFaceDilate = GetMaterialFloatOrDefault(originalMaterial, "_FaceDilate", 0f);

                bool hasCustomFaceColor = ColorDiffersFromWhite(origFaceColor);
                bool hasOutline = origOutlineWidth > 0.001f && origOutlineColor.a > 0.01f;

                string origName = originalMaterial.name ?? "null";
                bool isPreservedWhiteFaceOutline = hasOutline
                    && (origName.IndexOf("Tutorial_Outline", StringComparison.OrdinalIgnoreCase) >= 0
                        || origName.IndexOf("HSceneResult_Outline_pink1", StringComparison.OrdinalIgnoreCase) >= 0);
                if (!hasCustomFaceColor && !isPreservedWhiteFaceOutline)
                {
                    if (loggedTMPMaterialOriginalNames.Add(origName))
                    {
                        Logger.LogInfo(
                            $"[TTFLoader {PLUGIN_VERSION}][TMP MATERIAL] font='{dynamicTMPFont.name}', " +
                            $"original='{origName}', cloned=false, " +
                            $"shader='{(baseMat.shader != null ? baseMat.shader.name : "null")}', " +
                            $"atlas='{runtimeTMPAtlas.name}'");
                    }
                    return baseMat;
                }

                int origId = originalMaterial.GetInstanceID();
                Material cached;
                if (customTMPMaterialByOriginalId.TryGetValue(origId, out cached) && cached != null)
                    return cached;

                // TMP 的描边一半向外、一半向内扩展；保持 safeFaceDilate >= safeOutlineWidth + 0.03f，
                // 避免描边向内吃空较细笔画。
                float safeOutlineWidth = hasOutline ? Mathf.Clamp(origOutlineWidth * 0.45f, 0f, 0.16f) : 0f;
                float safeOutlineSoftness = hasOutline ? Mathf.Clamp(origOutlineSoftness * 0.3f, 0f, 0.03f) : 0f;
                float safeFaceDilate = hasOutline
                    ? Mathf.Clamp(Mathf.Max(origFaceDilate * 0.55f, safeOutlineWidth + 0.03f), 0f, 0.22f)
                    : Mathf.Clamp(origFaceDilate * 0.15f, -0.05f, 0.05f);

                Material cloned = new Material(baseMat);
                cloned.name = $"{baseMat.name} [{origName}]";
                cloned.hideFlags = HideFlags.HideAndDontSave;

                SetMaterialColorIfPresent(cloned, "_FaceColor", origFaceColor);
                SetMaterialColorIfPresent(cloned, "_OutlineColor", hasOutline ? origOutlineColor : new Color(0f, 0f, 0f, 0f));
                SetMaterialFloatIfPresent(cloned, "_OutlineWidth", safeOutlineWidth);
                SetMaterialFloatIfPresent(cloned, "_OutlineSoftness", safeOutlineSoftness);
                SetMaterialFloatIfPresent(cloned, "_FaceDilate", safeFaceDilate);

                try
                {
                    if (safeOutlineWidth > 0.001f)
                        cloned.EnableKeyword("OUTLINE_ON");
                    else
                        cloned.DisableKeyword("OUTLINE_ON");
                }
                catch { }

                try { TMPro.ShaderUtilities.UpdateShaderRatios(cloned); } catch { }

                customTMPMaterialByOriginalId[origId] = cloned;
                ownedCustomTMPMaterialIds.Add(cloned.GetInstanceID());

                if (loggedTMPMaterialOriginalNames.Add(origName))
                {
                    Logger.LogInfo(
                        $"[TTFLoader {PLUGIN_VERSION}][TMP MATERIAL] font='{dynamicTMPFont.name}', " +
                        $"original='{origName}', cloned=true, " +
                        $"faceColor=({origFaceColor.r:F2},{origFaceColor.g:F2},{origFaceColor.b:F2},{origFaceColor.a:F2}), " +
                        $"outlineColor=({origOutlineColor.r:F2},{origOutlineColor.g:F2},{origOutlineColor.b:F2},{origOutlineColor.a:F2}), " +
                        $"outlineWidth={safeOutlineWidth:F3}, faceDilate={safeFaceDilate:F3}");
                }

                return cloned;
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[TTFLoader {PLUGIN_VERSION}][TMP MATERIAL] custom font material preparation failed: {ex.Message}");
                return baseMat;
            }
        }

        private static void SetMaterialFloatIfPresent(Material material, string propertyName, float value)
        {
            if (material == null || string.IsNullOrEmpty(propertyName))
                return;

            try
            {
                if (material.HasProperty(propertyName))
                    material.SetFloat(propertyName, value);
            }
            catch { }
        }

        private static void SetMaterialColorIfPresent(Material material, string propertyName, Color value)
        {
            if (material == null || string.IsNullOrEmpty(propertyName))
                return;

            try
            {
                if (material.HasProperty(propertyName))
                    material.SetColor(propertyName, value);
            }
            catch { }
        }

        /// <summary>
        /// 只准备一次 dynamicTMPFont.material：绑定 Atlas、清零描边/Underlay 参数。
        /// StencilMaterial.Add 会按 (baseMat, stencilId, ...) 缓存克隆，重复改写材质会造成缓存漂移。
        /// 这里绝不改写 _Stencil 系列与 _ColorMask，保持 Mask / Stencil 参数原样。
        /// </summary>
        private void PrepareDynamicTMPMaterialOnce()
        {
            ClearCachedCustomTMPMaterials();

            if (dynamicTMPFont == null)
                return;

            try
            {
                runtimeTMPAtlas = dynamicTMPFont.atlasTexture;
                if (runtimeTMPAtlas == null)
                {
                    Logger.LogWarning($"[TTFLoader {PLUGIN_VERSION}][TMP ATLAS] dynamic FontAsset has null atlasTexture.");
                    return;
                }

                if (string.IsNullOrEmpty(runtimeTMPAtlas.name))
                    runtimeTMPAtlas.name = "TTFLoader_Custom_Atlas";

                Material mat = dynamicTMPFont.material;
                if (mat == null)
                    return;

                mat.mainTexture = runtimeTMPAtlas;
                try { mat.SetTexture(TMPro.ShaderUtilities.ID_MainTex, runtimeTMPAtlas); } catch { }

                // 清除 TMP 标准 Distance Field Shader 的描边 / Underlay 参数。
                // 不修改 FaceColor，由 TMP_Text 自身负责文本颜色。
                SetMaterialFloatIfPresent(mat, "_OutlineWidth", 0f);
                SetMaterialFloatIfPresent(mat, "_OutlineSoftness", 0f);
                SetMaterialFloatIfPresent(mat, "_UnderlayDilate", 0f);
                SetMaterialFloatIfPresent(mat, "_UnderlaySoftness", 0f);
                SetMaterialFloatIfPresent(mat, "_UnderlayOffsetX", 0f);
                SetMaterialFloatIfPresent(mat, "_UnderlayOffsetY", 0f);
                SetMaterialFloatIfPresent(mat, "_FaceDilate", 0f);
                SetMaterialColorIfPresent(mat, "_OutlineColor", new Color(0f, 0f, 0f, 0f));
                SetMaterialColorIfPresent(mat, "_UnderlayColor", new Color(0f, 0f, 0f, 0f));

                // 某些 TMP 1.4 shader 版本通过 keyword 控制 OUTLINE/UNDERLAY。
                try
                {
                    mat.DisableKeyword("OUTLINE_ON");
                    mat.DisableKeyword("UNDERLAY_ON");
                }
                catch { }

                preparedTMPMaterialId = mat.GetInstanceID();
                preparedTMPAtlasId = runtimeTMPAtlas.GetInstanceID();

                Logger.LogInfo(
                    $"[TTFLoader {PLUGIN_VERSION}][TMP MATERIAL PREPARE] font='{dynamicTMPFont.name}', " +
                    $"materialId={preparedTMPMaterialId}, atlasId={preparedTMPAtlasId}, " +
                    $"size={runtimeTMPAtlas.width}x{runtimeTMPAtlas.height}");
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[TTFLoader {PLUGIN_VERSION}][TMP MATERIAL] prepare once failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 确保 custom font TMP FontAsset 的 Material 绑定到真实 Atlas，
        /// 仅当 material 实例或 atlas 实例变化时才重新准备。
        /// </summary>
        private void EnsureDynamicTMPMaterialReady()
        {
            if (dynamicTMPFont == null)
                return;

            try
            {
                Texture atlas = dynamicTMPFont.atlasTexture;
                Material mat = dynamicTMPFont.material;
                int atlasId = atlas != null ? atlas.GetInstanceID() : 0;
                int materialId = mat != null ? mat.GetInstanceID() : 0;

                if (runtimeTMPAtlas != atlas
                    || atlasId != preparedTMPAtlasId
                    || materialId != preparedTMPMaterialId)
                {
                    PrepareDynamicTMPMaterialOnce();
                }
            }
            catch (Exception ex)
            {
                Logger.LogWarning($"[TTFLoader {PLUGIN_VERSION}][TMP ATLAS] initialization failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 将当前字符串中自定义 TTF 支持的字符提前加入 Dynamic TMP FontAsset。
        /// U+180E 由专用兼容层处理，不写入任何 FontAsset 表。
        /// </summary>
        private bool EnsureCustomTMPCharacters(string value)
        {
            if (dynamicTMPFont == null || string.IsNullOrEmpty(value))
                return false;

            try
            {
                StringBuilder needed = null;
                HashSet<char> seen = null;

                for (int i = 0; i < value.Length; i++)
                {
                    char ch = value[i];
                    // U+180E 由 GetTextElement 代理处理；绝不提交给 TryAddCharacters，
                    // 从源头避免 TMP_FontAsset character/glyph table 被写入。
                    if (ch == '\u180E')
                        continue;
                    if (IsIgnorableControlCharacter(ch))
                        continue;
                    if (char.IsHighSurrogate(ch))
                    {
                        if (i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
                            i++;
                        continue;
                    }
                    if (char.IsLowSurrogate(ch))
                        continue;
                    if (knownPresentTMPChars.Contains(ch))
                        continue;

                    bool present = false;
                    try { present = dynamicTMPFont.HasCharacter(ch); } catch { }
                    if (present)
                    {
                        knownPresentTMPChars.Add(ch);
                        continue;
                    }

                    if (seen == null)
                    {
                        seen = new HashSet<char>();
                        needed = new StringBuilder();
                    }
                    if (seen.Add(ch))
                        needed.Append(ch);
                }

                if (needed == null || needed.Length == 0)
                    return false;

                string missing;
                dynamicTMPFont.TryAddCharacters(needed.ToString(), out missing);

                bool anyAdded = false;
                for (int i = 0; i < needed.Length; i++)
                {
                    char ch = needed[i];
                    bool added = string.IsNullOrEmpty(missing) || missing.IndexOf(ch) < 0;
                    if (added)
                    {
                        knownPresentTMPChars.Add(ch);
                        anyAdded = true;
                    }
                }

                if (!string.IsNullOrEmpty(missing))
                {
                    foreach (char ch in missing)
                    {
                        int cp = ch;
                        if (tmpMissingLogCount < TMP_MISSING_LOG_LIMIT && loggedMissingTMPCodePoints.Add(cp))
                        {
                            tmpMissingLogCount++;
                            Logger.LogWarning(
                                $"[TTFLoader {PLUGIN_VERSION}][CUSTOM TTF MISSING] {DescribeCodePoint(cp)} " +
                                "not supplied by the custom TTF; KKS main/fallback FontAsset will handle it.");
                        }
                    }
                }

                return anyAdded;
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"[TTFLoader {PLUGIN_VERSION}][CUSTOM TTF] TryAddCharacters failed (non-fatal): {ex.Message}");
                return false;
            }
        }

        private static void SetUIFontWithoutReentry(UnityEngine.UI.Text text, Font font)
        {
            if (text == null || font == null || text.font == font)
                return;

            try
            {
                applyingUIFont = true;
                text.font = font;
            }
            finally
            {
                applyingUIFont = false;
            }
        }

        private static void SetTMPFontWithoutReentry(TMP_Text text, TMP_FontAsset font)
        {
            if (text == null || font == null || text.font == font)
                return;

            try
            {
                applyingTMPFont = true;
                text.font = font;
            }
            finally
            {
                applyingTMPFont = false;
            }
        }

        // ==============================
        // TMP Material compatibility
        // ==============================
        // custom font 为主字体。白色字面材质直接复用无描边母版材质，仅彩色 _FaceColor 材质按需克隆
        // 并迁移颜色与安全外描边参数；Underlay 保持清零，Stencil / Mask 参数保持原样。

        // ========== 核心应用方法（供补丁调用） ==========

        private static void RecordFallbackOriginalUIFont(Font originalFont)
        {
            if (originalFont == null || originalFont == dynamicFont)
                return;
            if (originalFont.fontSize <= 0 || originalFont.lineHeight <= 0)
                return;

            float ratio = (float)originalFont.lineHeight / (float)originalFont.fontSize;
            if (ratio <= 0.5f || ratio >= 2.0f)
                return;

            bool isNewArial = string.Equals(originalFont.name, "Arial", StringComparison.OrdinalIgnoreCase);
            bool isFallbackArial = fallbackOriginalUIFont != null
                && string.Equals(fallbackOriginalUIFont.name, "Arial", StringComparison.OrdinalIgnoreCase);

            if (fallbackOriginalUIFont == null || (isFallbackArial && !isNewArial))
            {
                fallbackOriginalUIFont = originalFont;
                fallbackOriginalUIFontRatio = ratio;
            }
        }

        private static bool CleanupOrphanedClonedMixedOverlay(UnityEngine.UI.Text text)
        {
            if (text == null || text.transform.childCount == 0)
                return false;

            Transform orphan = text.transform.Find("__TTFLoader_MixedFontRuns");
            if (orphan == null)
                return false;

            if (text.color.a <= 0.001f)
            {
                var childTexts = orphan.GetComponentsInChildren<UnityEngine.UI.Text>(true);
                for (int i = 0; i < childTexts.Length; i++)
                {
                    if (childTexts[i] != null && childTexts[i].color.a > 0.001f)
                    {
                        text.color = childTexts[i].color;
                        break;
                    }
                }
            }

            UnityEngine.Object.Destroy(orphan.gameObject);
            return true;
        }

        /// <summary>
        /// 对单个 UnityEngine.UI.Text 应用自定义字体（批量扫描与 OnEnable 补丁共用同一套逻辑）。
        /// </summary>
        private UITextApplyResult ApplyFontToUIText(UnityEngine.UI.Text text)
        {
            if (dynamicFont == null || !dynamicFont.dynamic)
                return UITextApplyResult.Invalid;
            if (text == null || text.gameObject == null)
                return UITextApplyResult.Invalid;
            if (!text.gameObject.scene.IsValid())
                return UITextApplyResult.Invalid;
            if (text.gameObject.name == "FallbackGlyphRun" || text.gameObject.name == "CustomFontRun")
                return UITextApplyResult.Invalid;
            if (text.transform.parent != null && text.transform.parent.gameObject.name == "__TTFLoader_MixedFontRuns")
                return UITextApplyResult.Invalid;

            int id = text.GetInstanceID();

            bool hadTrackedMixedState = false;
            MixedUITextState existingState;
            if (mixedUIStates.TryGetValue(id, out existingState))
            {
                hadTrackedMixedState = true;
                // 混合字体 overlay 已存在：仅当源文本、字体归属与文本内容均未变化时保持稳定。
                if (existingState != null
                    && existingState.Source != null
                    && existingState.OverlayRoot != null
                    && (text.font == existingState.OriginalFont || text.font == dynamicFont)
                    && string.Equals(existingState.LastText, text.text, StringComparison.Ordinal))
                {
                    return UITextApplyResult.MixedFallback;
                }

                DestroyMixedUIState(id, true);
            }

            bool cleanedOrphanOverlay = !hadTrackedMixedState && CleanupOrphanedClonedMixedOverlay(text);

            // 已应用自定义字体：先用零分配快速路径确认所有字符都受支持，
            // 全部支持时直接返回，避免逐帧重复 CanDynamicUIFontRender。
            if (!cleanedOrphanOverlay && text.font == dynamicFont)
            {
                string current = text.text;
                if (string.IsNullOrEmpty(current))
                    return UITextApplyResult.CustomFont;

                bool allSupported = true;
                for (int i = 0; i < current.Length; i++)
                {
                    char ch = current[i];
                    if (IsIgnorableControlCharacter(ch))
                        continue;
                    if (char.IsHighSurrogate(ch) || char.IsLowSurrogate(ch))
                    {
                        allSupported = false;
                        break;
                    }
                    if (knownPresentUIChars.Contains(ch))
                        continue;
                    if (DynamicFontHasCharacter(ch))
                    {
                        knownPresentUIChars.Add(ch);
                        continue;
                    }
                    allSupported = false;
                    break;
                }

                if (allSupported)
                    return UITextApplyResult.CustomFont;
            }

            Font originalFont;
            if (!originalUIFontByInstanceId.TryGetValue(id, out originalFont))
            {
                originalFont = text.font != dynamicFont ? text.font : null;
                originalUIFontByInstanceId[id] = originalFont;
            }
            if (originalFont != null)
                RecordFallbackOriginalUIFont(originalFont);

            List<int> unsupported;
            if (CanDynamicUIFontRender(text, out unsupported))
            {
                RestoreSourceFromMixedIfNeeded(text);
                if (text.font != dynamicFont)
                    SetUIFontWithoutReentry(text, dynamicFont);
                return UITextApplyResult.CustomFont;
            }

            Font fallbackFont = originalFont != null ? originalFont : fallbackOriginalUIFont;
            if (fallbackFont == dynamicFont)
                fallbackFont = null;

            // 1) 最优先：如果原字体能表示为 OS 动态字体名，交给 Unity 自己逐 glyph fallback。
            Font composite = TryGetCompositeDynamicUIFont(fallbackFont);
            if (composite != null)
            {
                RestoreSourceFromMixedIfNeeded(text);
                SetUIFontWithoutReentry(text, composite);
                LogUnsupportedUICodePoints(unsupported);
                return UITextApplyResult.NativeFallback;
            }

            // 2) 原字体是游戏内嵌字体时，单行普通文本拆成多个可视 run：
            //    正文 run 使用自定义字体，仅缺失 glyph run 使用原字体。
            if (TryApplyMixedUIFontRuns(text, fallbackFont, unsupported))
                return UITextApplyResult.MixedFallback;

            // 3) 多行 / 富文本 / 无法安全拆分时，保留原字体作为最终兜底。
            RestoreSourceFromMixedIfNeeded(text);
            LogUnsupportedUICodePoints(unsupported);
            if (fallbackFont != null && text.font != fallbackFont)
                SetUIFontWithoutReentry(text, fallbackFont);
            return UITextApplyResult.WholeFallback;
        }

        /// <summary>
        /// 对单个 TMP_Text 应用自定义 TMP 字体。
        /// custom font 是主字体；KKS 原 FontAsset 作为 fallback。
        /// </summary>
        private bool ApplyFontToTMPText(TMP_Text text)
        {
            if (dynamicTMPFont == null || text == null || text.gameObject == null)
                return false;
            if (!text.gameObject.scene.IsValid())
                return false;

            EnsureDynamicTMPMaterialReady();

            int id = text.GetInstanceID();
            TMP_FontAsset originalFont;
            Material originalMaterial;

            if (!originalTMPFontByInstanceId.TryGetValue(id, out originalFont))
            {
                originalFont = text.font;
                if (originalFont == dynamicTMPFont)
                    originalFont = null;
                originalTMPFontByInstanceId[id] = originalFont;
            }

            Material currentMat = text.fontSharedMaterial;
            bool currentIsOwned = currentMat != null
                && (currentMat == dynamicTMPFont.material
                    || ownedCustomTMPMaterialIds.Contains(currentMat.GetInstanceID()));

            if (!originalTMPMaterialByInstanceId.TryGetValue(id, out originalMaterial))
            {
                if (!currentIsOwned)
                {
                    originalMaterial = currentMat;
                    originalTMPMaterialByInstanceId[id] = originalMaterial;
                }
            }
            else if (!currentIsOwned && currentMat != null && currentMat != originalMaterial)
            {
                originalMaterial = currentMat;
                originalTMPMaterialByInstanceId[id] = originalMaterial;
            }

            if (originalFont != null && originalFont != dynamicTMPFont)
                AddOriginalTMPFontAsFallback(originalFont);

            string currentText = text.text ?? string.Empty;

            bool fontChanged = text.font != dynamicTMPFont;
            if (fontChanged)
                SetTMPFontWithoutReentry(text, dynamicTMPFont);

            Material desired = originalMaterial != null
                ? GetOrCreateCustomTMPMaterial(originalMaterial)
                : (currentIsOwned ? currentMat : GetOrCreateCustomTMPMaterial(null));
            bool materialChanged = desired != null && text.fontSharedMaterial != desired;
            if (materialChanged)
                text.fontSharedMaterial = desired;

            bool charsAdded = EnsureCustomTMPCharacters(currentText);

            if (fontChanged || materialChanged || charsAdded)
            {
                try
                {
                    // 不在 set_font / OnEnable 的 Harmony Postfix 中强制 ForceMeshUpdate。
                    // KKS + TMP 1.4.x 在 FontAsset 动态补字/换材质尚未完成时立即强刷 mesh，
                    // 容易把 TMP 推进 SetArraySizes / ParseInputText 的不稳定状态。
                    // 仅标记 dirty，让 TMP 按正常 Canvas 渲染流程刷新。
                    text.SetVerticesDirty();
                    text.SetLayoutDirty();
                }
                catch { }
            }

            // font/material 变化时同步 Masking / Stencil / Clipping，并刷新 TMP_SubMeshUI 子网格。
            // 不在 OnEnable 内 ForceMeshUpdate；RecalculateClipping/Masking 只更新 stencil，不生成 mesh。
            if (fontChanged || materialChanged)
            {
                if (text is TextMeshProUGUI ugui)
                {
                    try
                    {
                        ugui.RecalculateClipping();
                        ugui.RecalculateMasking();
                        ugui.SetMaterialDirty();
                    }
                    catch { }

                    try
                    {
                        var subMeshes = ugui.GetComponentsInChildren<TMP_SubMeshUI>(true);
                        if (subMeshes != null)
                        {
                            foreach (TMP_SubMeshUI sub in subMeshes)
                            {
                                if (sub == null || !sub.gameObject.activeInHierarchy)
                                    continue;
                                try
                                {
                                    sub.RecalculateClipping();
                                    sub.RecalculateMasking();
                                    sub.SetMaterialDirty();
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }
            }

            AdjustHStatusTMPLayoutIfNeeded(text, null);
            return true;
        }

        private static bool IsHStatusCategoryName(string name)
        {
            return name == "Mune"
                || name == "Siri"
                || name == "Nip"
                || name == "Kokan"
                || name == "Anal"
                || name == "Houshi";
        }

        private void SyncHStatusPercentPair(TextMeshProUGUI numText, TextMeshProUGUI pctText, bool isOrb, string explicitDisplayText)
        {
            if (numText == null)
                return;

            EnsureCustomTMPCharacters("0123456789%");

            int id = numText.GetInstanceID();
            string displayText;
            if (explicitDisplayText != null)
            {
                displayText = explicitDisplayText;
                lastHStatusFormattedTextById[id] = displayText;
            }
            else if (!lastHStatusFormattedTextById.TryGetValue(id, out displayText) || displayText == null)
            {
                displayText = numText.text ?? string.Empty;
            }

            if (pctText != null && dynamicTMPFont != null && pctText.font != dynamicTMPFont)
                ApplyFontToTMPText(pctText);

            int numFontId = numText.font != null ? numText.font.GetInstanceID() : 0;
            int pctFontId = (pctText != null && pctText.font != null) ? pctText.font.GetInstanceID() : 0;
            string cacheKey = displayText + "|" + numFontId + "|" + pctFontId;
            string prevKey;
            bool hasPercent = displayText.IndexOf('%') >= 0;
            bool pctExpectedActive = !hasPercent;
            if (lastHStatusPercentTextById.TryGetValue(id, out prevKey)
                && string.Equals(prevKey, cacheKey, StringComparison.Ordinal)
                && (pctText == null || pctText.gameObject.activeSelf == pctExpectedActive))
            {
                return;
            }

            float centerX = isOrb ? -0.5f : -104f;
            float centerY = isOrb ? -23.5f : 4f;
            float numSize = isOrb ? 48f : 28f;
            float pctSize = isOrb ? 34f : 22f;
            float gap = isOrb ? 2f : 1.5f;
            float pctYOffset = isOrb ? -4.5f : -2.0f;
            float boxHeight = isOrb ? 64f : 36f;
            Vector2 anchor = isOrb ? new Vector2(0.5f, 0.5f) : new Vector2(1f, 0.5f);
            Vector2 pivot = new Vector2(0.5f, 0.5f);
            string measureText = string.IsNullOrEmpty(displayText) ? "0" : displayText;

            RectTransform numRt = numText.rectTransform;
            numRt.anchorMin = anchor;
            numRt.anchorMax = anchor;
            numRt.pivot = pivot;
            numText.margin = Vector4.zero;
            numText.characterSpacing = 0f;
            numText.alignment = TextAlignmentOptions.Center;
            numText.fontSize = numSize;

            if (hasPercent || pctText == null)
            {
                if (pctText != null && pctText.gameObject.activeSelf)
                    pctText.gameObject.SetActive(false);

                float onlyW = numText.GetPreferredValues(measureText).x;
                numRt.sizeDelta = new Vector2(Mathf.Max(32f, onlyW + 8f), boxHeight);
                numRt.anchoredPosition = new Vector2(centerX, centerY);
            }
            else
            {
                if (!pctText.gameObject.activeSelf)
                    pctText.gameObject.SetActive(true);

                RectTransform pctRt = pctText.rectTransform;
                pctRt.anchorMin = anchor;
                pctRt.anchorMax = anchor;
                pctRt.pivot = pivot;
                pctText.margin = Vector4.zero;
                pctText.characterSpacing = 0f;
                pctText.alignment = TextAlignmentOptions.Center;
                pctText.fontSize = pctSize;

                float numW = numText.GetPreferredValues(measureText).x;
                string pctSample = string.IsNullOrEmpty(pctText.text) ? "%" : pctText.text;
                float pctW = pctText.GetPreferredValues(pctSample).x;
                float totalW = numW + gap + pctW;
                float startX = centerX - totalW * 0.5f;

                numRt.sizeDelta = new Vector2(Mathf.Max(16f, numW + 4f), boxHeight);
                numRt.anchoredPosition = new Vector2(startX + numW * 0.5f, centerY);

                pctRt.sizeDelta = new Vector2(Mathf.Max(12f, pctW + 4f), boxHeight);
                pctRt.anchoredPosition = new Vector2(startX + numW + gap + pctW * 0.5f, centerY + pctYOffset);
            }

            lastHStatusPercentTextById[id] = cacheKey;
        }

        private void AdjustHStatusTMPLayoutIfNeeded(TMP_Text text, string explicitDisplayText = null)
        {
            if (!(text is TextMeshProUGUI ugui) || ugui.gameObject == null)
                return;

            string goName = ugui.gameObject.name;
            if (goName != "Name" && goName != "Title" && goName != "val" && goName != "TextMeshPro Text")
                return;

            Transform parent = ugui.transform.parent;
            if (parent == null)
                return;

            try
            {
                if (goName == "Name")
                {
                    if (!IsHStatusCategoryName(parent.name))
                        return;
                    Transform exp = parent.parent;
                    if (exp == null || exp.name != "Exp")
                        return;

                    int id = ugui.GetInstanceID();
                    if (!adjustedHStatusStaticIds.Add(id))
                        return;

                    ugui.fontSize = 26f;
                    ugui.alignment = TextAlignmentOptions.Center;
                    ugui.rectTransform.sizeDelta = new Vector2(200f, 36f);
                    ugui.rectTransform.anchoredPosition = new Vector2(8f, 0f);
                }
                else if (goName == "Title")
                {
                    if (parent.name != "Exp" || parent.Find("Mune") == null)
                        return;

                    int id = ugui.GetInstanceID();
                    if (!adjustedHStatusStaticIds.Add(id))
                        return;

                    ugui.fontSize = 31f;
                    ugui.alignment = TextAlignmentOptions.Bottom;
                    ugui.rectTransform.sizeDelta = new Vector2(220f, 50f);
                }
                else if (goName == "TextMeshPro Text")
                {
                    if (parent.name != "Cover")
                        return;
                    Transform gauge = parent.parent;
                    Transform baseTf = gauge != null ? gauge.parent : null;
                    Transform hexp = baseTf != null ? baseTf.parent : null;
                    if (gauge == null || gauge.name != "Gauge"
                        || baseTf == null || baseTf.name != "Base"
                        || hexp == null || hexp.name != "Hexp")
                        return;

                    Transform pctTf = parent.Find("TextMeshPro Text (1)");
                    TextMeshProUGUI pctText = pctTf != null ? pctTf.GetComponent<TextMeshProUGUI>() : null;
                    SyncHStatusPercentPair(ugui, pctText, true, explicitDisplayText);
                }
                else if (goName == "val")
                {
                    if (!IsHStatusCategoryName(parent.name))
                        return;
                    Transform exp = parent.parent;
                    if (exp == null || exp.name != "Exp")
                        return;

                    TextMeshProUGUI pctText = null;
                    int childCount = parent.childCount;
                    for (int i = 0; i < childCount; i++)
                    {
                        Transform child = parent.GetChild(i);
                        if (child != null && child.name.StartsWith("val (", StringComparison.Ordinal))
                        {
                            pctText = child.GetComponent<TextMeshProUGUI>();
                            if (pctText != null)
                                break;
                        }
                    }
                    SyncHStatusPercentPair(ugui, pctText, false, explicitDisplayText);
                }
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"[TTFLoader {PLUGIN_VERSION}][HSTATUS LAYOUT] adjust failed (non-fatal): {ex.Message}");
            }
        }
        private enum UITextApplyResult
        {
            Invalid,
            CustomFont,
            NativeFallback,
            MixedFallback,
            WholeFallback
        }

        // ========== Unity 生命周期 ==========

        void Awake()
        {
            Instance = this;
            Logger.LogInfo($"Plugin {PLUGIN_NAME} is loaded!");

            // 初始化字体目录路径
            fontsDirectory = BepInEx.Paths.GameRootPath;
            Logger.LogInfo($"TTF Loader initialized. Fonts directory: {fontsDirectory}");

            // 安装 Harmony 补丁
            try
            {
                harmony = new Harmony(PLUGIN_GUID);
                harmony.PatchAll();
                Logger.LogInfo("Harmony patches installed.");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Failed to install Harmony patches: {ex.Message}");
            }
        }

        void Start()
        {
            // 从预设的目录中查找并加载第一个可用的字体
            LoadDefaultFontFromDirectory();

            // 订阅场景加载完成事件，以便在新场景加载后应用字体
            SceneManager.sceneLoaded += OnSceneLoaded;
        }

        void OnDestroy()
        {
            // 取消订阅场景加载事件
            SceneManager.sceneLoaded -= OnSceneLoaded;

            // 移除 Harmony 补丁
            if (harmony != null)
            {
                harmony.UnpatchSelf();
                harmony = null;
            }
            Instance = null;

            if (pendingSceneApplyCoroutine != null)
            {
                StopCoroutine(pendingSceneApplyCoroutine);
                pendingSceneApplyCoroutine = null;
            }

            // 移除为 UI.Text 动态字体临时注册到 Windows 字体资源表的字体。
            UnregisterDynamicUIFont();

            foreach (var pair in new List<KeyValuePair<int, MixedUITextState>>(mixedUIStates))
                DestroyMixedUIState(pair.Key, true);

            foreach (var pair in compositeUIFontByOriginalFontId)
            {
                if (pair.Value != null)
                    UnityEngine.Object.Destroy(pair.Value);
            }
            compositeUIFontByOriginalFontId.Clear();

            originalUIFontByInstanceId.Clear();
            originalTMPFontByInstanceId.Clear();
            originalTMPMaterialByInstanceId.Clear();
            ClearCachedCustomTMPMaterials();
            loggedUnsupportedUICodePoints.Clear();
            registeredTMPFallbackInstanceIds.Clear();
            adjustedHStatusStaticIds.Clear();
            lastHStatusPercentTextById.Clear();
            lastHStatusFormattedTextById.Clear();
            tmpU180EProxyCharacters.Clear();
            tmpU180EProxyLogCount = 0;
            loggedMissingTMPCodePoints.Clear();
            tmpMissingLogCount = 0;
            preparedTMPMaterialId = 0;
            preparedTMPAtlasId = 0;
            loggedTMPMaterialOriginalNames.Clear();
            runtimeTMPAtlas = null;
            knownPresentUIChars.Clear();
            knownPresentTMPChars.Clear();
            dynamicFontLineHeightRatio = 0f;
            fallbackOriginalUIFont = null;
            fallbackOriginalUIFontRatio = 0f;
            loggedUISkippedDynamicFontWarning = false;

            if (dynamicFontIsEmbedded && dynamicFont != null)
            {
                try
                {
                    Font fontToDestroy = dynamicFont;
                    Material matToDestroy = fontToDestroy.material;
                    Texture texToDestroy = matToDestroy != null ? matToDestroy.mainTexture : null;
                    dynamicFont = null;
                    if (texToDestroy != null)
                        UnityEngine.Object.Destroy(texToDestroy);
                    if (matToDestroy != null)
                        UnityEngine.Object.Destroy(matToDestroy);
                    UnityEngine.Object.Destroy(fontToDestroy);
                }
                catch
                {
                    dynamicFont = null;
                }
            }
            dynamicFontFromOS = false;
            dynamicFontIsEmbedded = false;
        }

        private Coroutine pendingSceneApplyCoroutine;

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            // 不再调用 ClearFontAssetData。
            // TMP 1.4.x 的运行时 Dynamic FontAsset 在清空后会出现已 bootstrap 的字符仍然 TryAddCharacters 失败的问题。
            // 通过较小 sampling/padding + 跳过 inactive TMP 模板控制 atlas 占用即可。
            if (pendingSceneApplyCoroutine != null)
            {
                StopCoroutine(pendingSceneApplyCoroutine);
                pendingSceneApplyCoroutine = null;
            }
            pendingSceneApplyCoroutine = StartCoroutine(ApplyFontAfterDelay());
        }

        private IEnumerator ApplyFontAfterDelay()
        {
            yield return null; // 等待当前帧结束（等待 Unity UI 初始化）
            yield return null; // 再等一帧（更保险，确保所有 Start/Awake 完成）

            ApplyCustomFontToAllTexts();
            pendingSceneApplyCoroutine = null;
        }

        /// <summary>
        /// 查找场景中所有的 UI 文本组件并应用自定义字体。
        /// </summary>
        private void ApplyCustomFontToAllTexts(bool logResults = true)
        {
            int uiTextCount = 0;
            int uiNativeFallbackCount = 0;
            int uiMixedFallbackCount = 0;
            int uiWholeFallbackCount = 0;
            int tmpTextCount = 0;
            int tmpFallbackFontCountBefore = registeredTMPFallbackInstanceIds.Count;

            var aliveUIIds = new HashSet<int>();
            var aliveTMPIds = new HashSet<int>();

            if (dynamicFont != null && dynamicFont.dynamic)
            {
                var allTexts = UnityEngine.Resources.FindObjectsOfTypeAll<UnityEngine.UI.Text>();
                foreach (var text in allTexts)
                {
                    if (text == null || text.gameObject == null)
                        continue;
                    aliveUIIds.Add(text.GetInstanceID());

                    switch (ApplyFontToUIText(text))
                    {
                        case UITextApplyResult.CustomFont: uiTextCount++; break;
                        case UITextApplyResult.NativeFallback: uiNativeFallbackCount++; break;
                        case UITextApplyResult.MixedFallback: uiMixedFallbackCount++; break;
                        case UITextApplyResult.WholeFallback: uiWholeFallbackCount++; break;
                    }
                }
            }

            if (dynamicTMPFont != null)
            {
                var allTMPTexts = UnityEngine.Resources.FindObjectsOfTypeAll<TMPro.TMP_Text>();
                foreach (var text in allTMPTexts)
                {
                    if (text == null || text.gameObject == null)
                        continue;
                    aliveTMPIds.Add(text.GetInstanceID());

                    // Resources.FindObjectsOfTypeAll 会返回大量 inactive UI 模板。
                    // 这些模板无需提前占用唯一的 TMP 1.4 atlas；真正启用时 OnEnable Patch 会处理。
                    if (!text.gameObject.activeInHierarchy)
                        continue;

                    if (ApplyFontToTMPText(text))
                        tmpTextCount++;
                }
            }

            // 修剪已销毁实例的缓存，避免实例 ID 被复用后使用过期映射。
            if (dynamicFont != null && dynamicFont.dynamic)
            {
                var staleUIFontIds = new List<int>();
                foreach (int key in originalUIFontByInstanceId.Keys)
                {
                    if (!aliveUIIds.Contains(key))
                        staleUIFontIds.Add(key);
                }
                foreach (int key in staleUIFontIds)
                    originalUIFontByInstanceId.Remove(key);

                var orphanIds = new List<int>();
                foreach (var kv in mixedUIStates)
                {
                    if (!aliveUIIds.Contains(kv.Key)
                        || kv.Value == null
                        || kv.Value.Source == null
                        || kv.Value.OverlayRoot == null)
                    {
                        orphanIds.Add(kv.Key);
                    }
                }
                foreach (int id in orphanIds)
                    DestroyMixedUIState(id, false);
            }

            if (dynamicTMPFont != null)
            {
                var staleTMPFontIds = new List<int>();
                foreach (int key in originalTMPFontByInstanceId.Keys)
                {
                    if (!aliveTMPIds.Contains(key))
                        staleTMPFontIds.Add(key);
                }
                foreach (int key in staleTMPFontIds)
                    originalTMPFontByInstanceId.Remove(key);

                var staleTMPMaterialIds = new List<int>();
                foreach (int key in originalTMPMaterialByInstanceId.Keys)
                {
                    if (!aliveTMPIds.Contains(key))
                        staleTMPMaterialIds.Add(key);
                }
                foreach (int key in staleTMPMaterialIds)
                    originalTMPMaterialByInstanceId.Remove(key);

                adjustedHStatusStaticIds.RemoveWhere(key => !aliveTMPIds.Contains(key));

                var staleHStatusPercentIds = new List<int>();
                foreach (int key in lastHStatusPercentTextById.Keys)
                {
                    if (!aliveTMPIds.Contains(key))
                        staleHStatusPercentIds.Add(key);
                }
                foreach (int key in staleHStatusPercentIds)
                    lastHStatusPercentTextById.Remove(key);

                var staleHStatusFormattedIds = new List<int>();
                foreach (int key in lastHStatusFormattedTextById.Keys)
                {
                    if (!aliveTMPIds.Contains(key))
                        staleHStatusFormattedIds.Add(key);
                }
                foreach (int key in staleHStatusFormattedIds)
                    lastHStatusFormattedTextById.Remove(key);
            }

            if (logResults)
            {
                int newlyAddedTMPFallbacks = registeredTMPFallbackInstanceIds.Count - tmpFallbackFontCountBefore;
                Logger.LogInfo(
                    $"Applied custom font {PLUGIN_VERSION}. UI.Text={uiTextCount}, UI.NativeFallback={uiNativeFallbackCount}, " +
                    $"UI.MixedGlyphFallback={uiMixedFallbackCount}, UI.WholeFallback={uiWholeFallbackCount}, " +
                    $"TMP_Text={tmpTextCount}, TMP.NewFallbackFonts={newlyAddedTMPFallbacks}");
            }
        }

        // ========== 字体加载方法 ==========

        /// <summary>
        /// 按 .ttf -> .TTF -> .otf -> .OTF 顺序查找字体文件。
        /// </summary>
        private static string FindFontFilePath(string fontName)
        {
            if (string.IsNullOrEmpty(fontName) || string.IsNullOrEmpty(fontsDirectory))
                return null;

            string[] extensions = new string[] { ".ttf", ".TTF", ".otf", ".OTF" };
            for (int i = 0; i < extensions.Length; i++)
            {
                string candidate = Path.Combine(fontsDirectory, fontName + extensions[i]);
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        private void LoadDefaultFontFromDirectory()
        {
            try
            {
                // 优先扫描 .ttf / .TTF；若为空再扫描 .otf / .OTF（仅顶层目录）。
                // Windows 文件系统大小写不敏感，去重并做确定性排序。
                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string pattern in new string[] { "*.ttf", "*.TTF" })
                {
                    foreach (string path in Directory.GetFiles(fontsDirectory, pattern, SearchOption.TopDirectoryOnly))
                        candidates.Add(path);
                }
                if (candidates.Count == 0)
                {
                    foreach (string pattern in new string[] { "*.otf", "*.OTF" })
                    {
                        foreach (string path in Directory.GetFiles(fontsDirectory, pattern, SearchOption.TopDirectoryOnly))
                            candidates.Add(path);
                    }
                }

                if (candidates.Count == 0)
                {
                    Logger.LogWarning("No TTF/OTF font files found in the Fonts directory.");
                    return;
                }

                var ordered = new List<string>(candidates);
                ordered.Sort(StringComparer.OrdinalIgnoreCase);

                foreach (string ttfPath in ordered)
                {
                    string fontName = Path.GetFileNameWithoutExtension(ttfPath);
                    var customFont = LoadTMPTTF(fontName); // 尝试加载并创建 TMP_FontAsset

                    // LoadTMPTTF 内部会同时保存 UnityEngine.UI.Text 可用的 dynamicFont。
                    // TMP 创建成功则同时替换 TMP；TMP 创建失败时仍可以回退到 UI.Text。
                    if (customFont != null || dynamicFont != null)
                    {
                        dynamicTMPFont = customFont;
                        ApplyCustomFontToAllTexts();

                        if (customFont != null)
                            Logger.LogInfo($"Successfully loaded TMP/UI font: {fontName}");
                        else
                            Logger.LogWarning($"TMP font creation failed; using UI.Text fallback font: {fontName}");

                        return; // 成功加载一个就退出
                    }

                    Logger.LogWarning($"Failed to load font: {fontName}, trying next...");
                }

                Logger.LogError("Failed to load any font from the Fonts directory.");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Error loading default font from directory: {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>
        /// 加载 TTF 字体文件并返回 Unity Font 对象
        /// </summary>
        /// <param name="fontName">字体文件名（不含扩展名）</param>
        /// <param name="dynamic">是否创建动态字体（使用 CreateDynamicFontFromOSFont）</param>
        /// <returns>Unity Font 对象</returns>
        public Font LoadTTF(string fontName, bool dynamic = false)
        {
            string ttfPath = FindFontFilePath(fontName);
            if (ttfPath == null)
            {
                Logger.LogError($"TTF file not found: {fontName}");
                return null;
            }

            Logger.LogInfo($"Found TTF file: {ttfPath}");

            if (dynamic)
                return CreateDynamicUIFontFromTTF(ttfPath, fontName);

            // 非 dynamic 路径仅用于需要文件源数据的场景（例如 TMP）。
            try
            {
                return new Font(ttfPath);
            }
            catch (Exception ex)
            {
                Logger.LogError($"Unable to create file-backed Unity Font: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 规范 TMP FontAsset 的 m_FaceInfo，避免大 hhea 指标字体触发 Ellipsis/Truncate 提前中止。
        /// 优先读取字体 OS/2 表的 sTypoAscender/sTypoDescender 对齐原生基线；若无有效 OS/2 表则回退至 hhea 比例缩放。
        /// </summary>
        private void NormalizeTMPFaceInfo(TMP_FontAsset tmpFont, string ttfPath)
        {
            if (tmpFont == null)
                return;

            UnityEngine.TextCore.FaceInfo fi;
            try
            {
                fi = tmpFont.faceInfo;
            }
            catch (Exception ex)
            {
                Logger.LogDebug($"[TTFLoader {PLUGIN_VERSION}][TMP FACEINFO] read failed (non-fatal): {ex.Message}");
                return;
            }

            if (fi.pointSize <= 0)
                return;

            const float MaxSafeSpanRatio = 1.05f;
            const float TargetSpanRatio = 1.00f;

            float pt = fi.pointSize;
            float origAscent = fi.ascentLine;
            float origDescent = fi.descentLine;
            float origLineHeight = fi.lineHeight;
            float origSpan = origAscent - origDescent;

            bool changed = false;
            string source = "kept";

            if (origSpan > pt * MaxSafeSpanRatio)
            {
                bool appliedOS2 = false;
                if (!string.IsNullOrEmpty(ttfPath))
                {
                    try
                    {
                        byte[] fontBytes = File.ReadAllBytes(ttfPath);
                        int upem, typoAsc, typoDesc, typoGap;
                        if (TryReadTTFOS2TypoMetrics(fontBytes, out upem, out typoAsc, out typoDesc, out typoGap))
                        {
                            float ascRatio = (float)typoAsc / (float)upem;
                            float descRatio = (float)typoDesc / (float)upem;
                            float spanRatio = ascRatio - descRatio;
                            if (spanRatio > MaxSafeSpanRatio)
                            {
                                float scale = TargetSpanRatio / spanRatio;
                                ascRatio *= scale;
                                descRatio *= scale;
                                spanRatio = TargetSpanRatio;
                            }
                            if (spanRatio >= 0.80f && spanRatio <= MaxSafeSpanRatio)
                            {
                                fi.ascentLine = pt * ascRatio;
                                fi.descentLine = pt * descRatio;
                                appliedOS2 = true;
                                changed = true;
                                source = "OS/2";
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.LogDebug($"[TTFLoader {PLUGIN_VERSION}][TMP FACEINFO] OS/2 read failed (non-fatal): {ex.Message}");
                    }
                }

                if (!appliedOS2)
                {
                    float spanScale = (pt * TargetSpanRatio) / origSpan;
                    fi.ascentLine = origAscent * spanScale;
                    fi.descentLine = origDescent * spanScale;
                    changed = true;
                    source = "hhea";
                }
            }

            if (origLineHeight > pt * MaxSafeSpanRatio)
            {
                fi.lineHeight = pt * TargetSpanRatio;
                changed = true;
                if (source == "kept")
                    source = "hhea";
            }

            if (changed)
            {
                try
                {
                    tmpFont.faceInfo = fi;
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"[TTFLoader {PLUGIN_VERSION}][TMP FACEINFO] write back failed (non-fatal): {ex.Message}");
                    return;
                }

                Logger.LogInfo(
                    $"[TTFLoader {PLUGIN_VERSION}][TMP FACEINFO] normalized '{tmpFont.name}' " +
                    $"source={source}, " +
                    $"pointSize={pt}, " +
                    $"ascent={origAscent}->{fi.ascentLine}, " +
                    $"descent={origDescent}->{fi.descentLine}, " +
                    $"lineHeight={origLineHeight}->{fi.lineHeight}, " +
                    $"capLine={fi.capLine}, meanLine={fi.meanLine}");
            }
            else
            {
                Logger.LogInfo(
                    $"[TTFLoader {PLUGIN_VERSION}][TMP FACEINFO] kept '{tmpFont.name}' " +
                    $"source={source}, " +
                    $"pointSize={pt}, " +
                    $"ascent={fi.ascentLine}, " +
                    $"descent={fi.descentLine}, " +
                    $"lineHeight={fi.lineHeight}, " +
                    $"capLine={fi.capLine}, meanLine={fi.meanLine}");
            }
        }

        /// <summary>
        /// 加载 TTF 字体并创建 TMP_FontAsset 对象
        /// </summary>
        /// <param name="fontName">字体文件名（不含扩展名）</param>
        /// <returns>TMP_FontAsset 对象</returns>
        public TMP_FontAsset LoadTMPTTF(string fontName)
        {
            string ttfPath = FindFontFilePath(fontName);
            if (ttfPath == null)
            {
                Logger.LogError($"TTF file not found: {fontName}");
                return null;
            }

            TMP_FontAsset createdTmpFont = null;
            bool triedDynamicUI = false;

            try
            {
                Logger.LogInfo($"Found TTF file: {ttfPath}");

                // IMPORTANT for Unity 2019 / TMP 1.4:
                // TMP_FontAsset.CreateFontAsset(Font) calls FontEngine.LoadFontFace(Font).
                // A Font created via CreateDynamicFontFromOSFont can exist as a Unity object
                // while still not exposing the source font data required by FontEngine.
                // The original plugin instead constructs Font directly from the TTF path.
                Font fileFont = new Font(ttfPath);
                if (fileFont == null)
                {
                    Logger.LogError($"new Font(ttfPath) returned null: {ttfPath}");
                    return null;
                }

                Logger.LogInfo($"Created Unity Font directly from TTF file: {fontName}");

                // UI.Text 必须单独使用真正的 Dynamic Font。
                // 不再把 fileFont 直接赋给 UI.Text，否则 BestFit / 动态字号 / 样式会报错。
                triedDynamicUI = true;
                dynamicFont = CreateDynamicUIFontFromTTF(ttfPath, fontName);
                if (dynamicFont != null)
                {
                    knownPresentUIChars.Clear();
                    Logger.LogInfo($"Dynamic UI.Text font ready: {dynamicFont.name}");
                }
                else
                    Logger.LogWarning("Dynamic UI.Text font unavailable; UI.Text replacement is disabled, TMP replacement will continue.");

                // CJK 字体不能使用 TMP CreateFontAsset(Font) 的默认小 atlas。
                // FreeH / HScene 会一次创建数百个 TMP_Text，并包含大量中日文字形；
                // 默认 atlas 很容易在进入动作菜单前后耗尽，表现为 font 字段正确但文字不再渲染。
                // TMP 1.4 支持运行时 Dynamic Font Asset，因此显式提高 atlas 容量。
                TMP_FontAsset tmpFont = TMP_FontAsset.CreateFontAsset(
                    fileFont,
                    TMP_SAMPLING_POINT_SIZE,
                    TMP_ATLAS_PADDING,
                    UnityEngine.TextCore.LowLevel.GlyphRenderMode.SDFAA,
                    TMP_ATLAS_SIZE,
                    TMP_ATLAS_SIZE,
                    TMPro.AtlasPopulationMode.Dynamic);

                if (tmpFont != null)
                {
                    tmpFont.name = fontName;
                    createdTmpFont = tmpFont;
                    knownPresentTMPChars.Clear();

                    // 规范 m_FaceInfo 的 ascent/descent/lineHeight，避免 Ellipsis/Truncate 在
                    // 大 hhea 指标字体下（如 Source Han / Noto CJK）提前以 ETX 中止行 0。
                    NormalizeTMPFaceInfo(tmpFont, ttfPath);

                    // 先放入最基础字符，确保运行时 FontAsset 的 atlas/material 完成初始化。
                    try
                    {
                        string bootstrapMissing;
                        bool bootstrapOk = tmpFont.TryAddCharacters("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789あいうえお日本語中文", out bootstrapMissing);
                        Texture bootstrapAtlas = tmpFont.atlasTexture;
                        Logger.LogInfo(
                            $"TMP bootstrap: ok={bootstrapOk}, missing='{bootstrapMissing ?? string.Empty}', " +
                            $"atlasObj={(bootstrapAtlas != null)}, atlasSize={(bootstrapAtlas != null ? bootstrapAtlas.width : -1)}x{(bootstrapAtlas != null ? bootstrapAtlas.height : -1)}, " +
                            $"glyphs={(tmpFont.glyphTable != null ? tmpFont.glyphTable.Count : -1)}, chars={(tmpFont.characterTable != null ? tmpFont.characterTable.Count : -1)}");
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning($"TMP bootstrap failed (non-fatal): {ex.Message}");
                    }

                    dynamicTMPFont = tmpFont;
                    EnsureDynamicTMPMaterialReady();
                    Logger.LogInfo(
                        $"Successfully created TMP dynamic font: {fontName}, " +
                        $"atlas={tmpFont.atlasWidth}x{tmpFont.atlasHeight}, sampling={TMP_SAMPLING_POINT_SIZE}, padding={TMP_ATLAS_PADDING}");
                    return tmpFont;
                }

                Logger.LogWarning($"Direct TTF -> TMP creation failed for: {fontName}");
            }
            catch (Exception ex)
            {
                Logger.LogError($"Direct TTF -> TMP creation threw for {fontName}: {ex.Message}\n{ex.StackTrace}");
                if (createdTmpFont != null && dynamicTMPFont == createdTmpFont)
                    dynamicTMPFont = null;
            }

            // TMP 创建失败不影响已经独立创建好的 Dynamic UI.Text 字体。
            // 若前面已经尝试过 CreateDynamicUIFontFromTTF（无论成功或返回 null），不再重复调用，
            // 避免重复注册字体与重复打印跳过警告。
            if (dynamicFont == null && !triedDynamicUI)
            {
                triedDynamicUI = true;
                try
                {
                    dynamicFont = LoadTTF(fontName, true);
                    if (dynamicFont != null)
                        knownPresentUIChars.Clear();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning($"Dynamic UI.Text fallback creation failed: {ex.Message}");
                }
            }

            return null;
        }

        // ==============================
        // U+180E / TMP 1.4.0 兼容层
        // ==============================
        // 保留 TMP_Text.text 原样；不修改 FontAsset 的 Character/Glyph 表。
        // GetTextElement 返回临时零宽 Character，GenerateTextMesh 仅跳过其可见网格写入。

        private static TMP_Character FindZeroWidthCharacterInFont(TMP_FontAsset fontAsset)
        {
            if (fontAsset == null)
                return null;

            try
            {
                Dictionary<uint, TMP_Character> table = fontAsset.characterLookupTable;
                if (table == null)
                    return null;

                // 优先使用语义明确的零宽格式字符。
                uint[] preferred = { 0x200B, 0x2060, 0xFEFF };
                for (int i = 0; i < preferred.Length; i++)
                {
                    TMP_Character candidate;
                    if (table.TryGetValue(preferred[i], out candidate)
                        && candidate != null
                        && candidate.glyph != null)
                    {
                        return candidate;
                    }
                }

                // 如果该 FontAsset 没有上述字符，则寻找任意真正零 advance 的 Glyph。
                // 这里只读 FontAsset 表，不做任何修改。
                foreach (KeyValuePair<uint, TMP_Character> pair in table)
                {
                    TMP_Character candidate = pair.Value;
                    if (candidate == null || candidate.glyph == null)
                        continue;

                    if (Math.Abs(candidate.glyph.metrics.horizontalAdvance) < 0.0001f)
                        return candidate;
                }
            }
            catch
            {
                // FontAsset 正在初始化/销毁时读取表可能失败；交给调用方继续 fallback。
            }

            return null;
        }

        private static TMP_Character GetOrCreateU180EProxy(TMP_FontAsset preferredFont)
        {
            // 第一优先级：当前 TMP 正在搜索的 FontAsset。
            TMP_FontAsset sourceFont = preferredFont;
            TMP_Character sourceCharacter = FindZeroWidthCharacterInFont(sourceFont);

            // 第二优先级：TTFLoader 自己的 custom FontAsset。
            if (sourceCharacter == null && dynamicTMPFont != null && dynamicTMPFont != sourceFont)
            {
                sourceFont = dynamicTMPFont;
                sourceCharacter = FindZeroWidthCharacterInFont(sourceFont);
            }

            // 第三优先级：TMP 默认 FontAsset。
            if (sourceCharacter == null)
            {
                try
                {
                    TMP_FontAsset defaultFont = TMP_Settings.defaultFontAsset;
                    if (defaultFont != null && defaultFont != sourceFont)
                    {
                        sourceFont = defaultFont;
                        sourceCharacter = FindZeroWidthCharacterInFont(sourceFont);
                    }
                }
                catch
                {
                    // 非致命：没有默认 FontAsset 时直接失败。
                }
            }

            if (sourceCharacter == null || sourceCharacter.glyph == null || sourceFont == null)
                return null;

            int sourceId = sourceFont.GetInstanceID();

            TMP_Character cached;
            if (tmpU180EProxyCharacters.TryGetValue(sourceId, out cached)
                && cached != null
                && cached.glyph != null)
            {
                return cached;
            }

            try
            {
                // 仅创建一个托管对象；不调用 AddCharacter，不写 characterTable，
                // 不写 characterLookupTable，也不创建新的 TextCore.Glyph。
                TMP_Character proxy = new TMP_Character(
                    0x180E,
                    sourceFont,
                    sourceCharacter.glyph);

                tmpU180EProxyCharacters[sourceId] = proxy;

                if (tmpU180EProxyLogCount < TMP_U180E_PROXY_LOG_LIMIT)
                {
                    tmpU180EProxyLogCount++;
                    Instance?.Logger?.LogInfo(
                        $"[TTFLoader {PLUGIN_VERSION}][U+180E PROXY] sourceFont='{sourceFont.name}', " +
                        $"sourceUnicode=U+{sourceCharacter.unicode:X4}, glyphIndex={sourceCharacter.glyphIndex}, " +
                        "FontAsset tables unchanged=True");
                }

                return proxy;
            }
            catch (Exception ex)
            {
                Instance?.Logger?.LogDebug(
                    $"[TTFLoader {PLUGIN_VERSION}][U+180E PROXY] creation failed: {ex.Message}");
                return null;
            }
        }

        private static bool IsU180ECharacter(TMP_Text text, int characterIndex)
        {
            if (text == null || characterIndex < 0)
                return false;

            try
            {
                TMP_TextInfo info = text.textInfo;
                if (info == null || info.characterInfo == null
                    || characterIndex >= info.characterInfo.Length)
                    return false;

                return info.characterInfo[characterIndex].character == '\u180E';
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// GenerateTextMesh Phase II 的局部 visibility gate。
        /// 注意：这里只返回 false 给 GenerateTextMesh 的“是否写 mesh”局部变量，
        /// 不修改 CharacterInfo.isVisible，不修改 TMP_Text.text。
        /// </summary>
        private static bool KeepGenerateTextMeshCharacterVisible(
            bool currentVisible,
            TMP_Text text,
            int characterIndex)
        {
            if (!currentVisible)
                return false;

            if (IsU180ECharacter(text, characterIndex))
                return false;

            return true;
        }

        /// <summary>
        /// TMP_Text.GetTextElement 的 Prefix。
        /// U+180E 返回复用现有零宽 Glyph 的临时 Character，避免进入 missing-glyph 路径。
        /// </summary>
        [HarmonyPatch]
        private static class TMPTextGetTextElementPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(TMP_Text),
                    "GetTextElement",
                    new Type[]
                    {
                        typeof(uint),
                        typeof(TMP_FontAsset),
                        typeof(FontStyles),
                        typeof(FontWeight),
                        typeof(bool).MakeByRefType()
                    });
            }

            private static bool Prefix(
                uint unicode,
                TMP_FontAsset fontAsset,
                FontStyles fontStyle,
                FontWeight fontWeight,
                ref bool isUsingAlternativeTypeface,
                ref TMP_TextElement __result)
            {
                if (unicode != 0x180E)
                    return true;

                // 这里故意不调用原方法，也不访问/修改 FontAsset 的 Character/Glyph 表。
                TMP_Character proxy = GetOrCreateU180EProxy(fontAsset);
                if (proxy == null)
                {
                    // 没有可复用的零宽 Glyph 时，让 TMP 原始 fallback 逻辑继续工作。
                    return true;
                }

                isUsingAlternativeTypeface = false;
                __result = proxy;
                return false;
            }
        }

        /// <summary>
        /// KKS Unity.TextMeshPro 1.4.0：在 GenerateTextMesh 的 Phase II visibility gate
        /// 处仅关闭 U+180E 的网格写入分支，不修改 CharacterInfo.isVisible 或原始文本。
        /// </summary>
        [HarmonyPatch(typeof(TextMeshProUGUI), "GenerateTextMesh")]
        private static class TMPUGUIGenerateTextMeshPatch
        {
            private static IEnumerable<CodeInstruction> Transpiler(
                IEnumerable<CodeInstruction> instructions)
            {
                List<CodeInstruction> codes = new List<CodeInstruction>(instructions);
                bool patched = false;

                FieldInfo isVisibleField =
                    AccessTools.Field(typeof(TMP_CharacterInfo), "isVisible");

                if (isVisibleField == null)
                {
                    Instance?.Logger?.LogError(
                        $"[TTFLoader {PLUGIN_VERSION}][U+180E PATCH] TMP_CharacterInfo.isVisible field not found.");
                    return codes;
                }

                for (int i = 0; i < codes.Count - 3; i++)
                {
                    // 目标模式：
                    //
                    //   ... ldfld TMP_CharacterInfo.isVisible
                    //       stloc   isCharacterVisible
                    //       ldloc   isCharacterVisible
                    //       brfalse ...
                    //
                    // 这是 KKS 自带 TMP 1.4.0 GenerateTextMesh Phase II 的实际 gate。
                    if (!IsFieldLoad(codes[i], isVisibleField))
                        continue;

                    int visibleLocal;
                    if (!TryGetStoreLocal(codes[i + 1], out visibleLocal))
                        continue;

                    int loadedVisibleLocal;
                    if (!TryGetLoadLocal(codes[i + 2], out loadedVisibleLocal)
                        || loadedVisibleLocal != visibleLocal)
                        continue;

                    if (!IsBranchFalse(codes[i + 3]))
                        continue;

                    int characterIndexLocal;
                    if (!TryFindCharacterIndexLocalBeforeIsVisible(codes, i, out characterIndexLocal))
                    {
                        Instance?.Logger?.LogWarning(
                            $"[TTFLoader {PLUGIN_VERSION}][U+180E PATCH] Found isVisible gate, " +
                            "but could not identify GenerateTextMesh character-index local. " +
                            "Patch skipped to avoid unsafe IL modification.");
                        continue;
                    }

                    // 在 stloc visibleLocal 后插入：
                    //
                    //   ldloc visibleLocal
                    //   ldarg.0
                    //   ldloc characterIndexLocal
                    //   call KeepGenerateTextMeshCharacterVisible
                    //   stloc visibleLocal
                    //
                    // 原来的 ldloc visibleLocal / brfalse 随后继续执行。
                    List<CodeInstruction> injected = new List<CodeInstruction>
                    {
                        MakeLoadLocal(visibleLocal),
                        new CodeInstruction(OpCodes.Ldarg_0),
                        MakeLoadLocal(characterIndexLocal),
                        new CodeInstruction(
                            OpCodes.Call,
                            AccessTools.Method(
                                typeof(TTFLoaderPlugin),
                                "KeepGenerateTextMeshCharacterVisible",
                                new Type[]
                                {
                                    typeof(bool),
                                    typeof(TMP_Text),
                                    typeof(int)
                                })),
                        MakeStoreLocal(visibleLocal)
                    };

                    codes.InsertRange(i + 2, injected);
                    patched = true;

                    Instance?.Logger?.LogInfo(
                        $"[TTFLoader {PLUGIN_VERSION}][U+180E PATCH] TextMeshProUGUI.GenerateTextMesh patched. " +
                        $"visibilityLocal={visibleLocal}, characterIndexLocal={characterIndexLocal}");

                    // KKS 1.4.0 只有一个目标 gate；只 patch 一次，避免误改其它逻辑。
                    break;
                }

                if (!patched)
                {
                    Instance?.Logger?.LogError(
                        $"[TTFLoader {PLUGIN_VERSION}][U+180E PATCH] GenerateTextMesh visibility gate not found. " +
                        "U+180E mesh suppression was NOT installed.");
                }

                return codes;
            }

            private static bool IsFieldLoad(CodeInstruction instruction, FieldInfo field)
            {
                if (instruction == null)
                    return false;

                if (instruction.opcode != OpCodes.Ldfld
                    && instruction.opcode != OpCodes.Ldflda)
                    return false;

                return instruction.operand is FieldInfo
                    && (FieldInfo)instruction.operand == field;
            }

            private static bool TryGetStoreLocal(CodeInstruction instruction, out int index)
            {
                index = -1;
                if (instruction == null)
                    return false;

                return TryGetLocalIndex(instruction, true, out index);
            }

            private static bool TryGetLoadLocal(CodeInstruction instruction, out int index)
            {
                index = -1;
                if (instruction == null)
                    return false;

                return TryGetLocalIndex(instruction, false, out index);
            }

            private static bool TryGetLocalIndex(
                CodeInstruction instruction,
                bool store,
                out int index)
            {
                index = -1;
                OpCode op = instruction.opcode;

                if (!store)
                {
                    if (op == OpCodes.Ldloc_0) { index = 0; return true; }
                    if (op == OpCodes.Ldloc_1) { index = 1; return true; }
                    if (op == OpCodes.Ldloc_2) { index = 2; return true; }
                    if (op == OpCodes.Ldloc_3) { index = 3; return true; }
                    if (op == OpCodes.Ldloc || op == OpCodes.Ldloc_S)
                    {
                        return TryConvertLocalOperand(instruction.operand, out index);
                    }
                }
                else
                {
                    if (op == OpCodes.Stloc_0) { index = 0; return true; }
                    if (op == OpCodes.Stloc_1) { index = 1; return true; }
                    if (op == OpCodes.Stloc_2) { index = 2; return true; }
                    if (op == OpCodes.Stloc_3) { index = 3; return true; }
                    if (op == OpCodes.Stloc || op == OpCodes.Stloc_S)
                    {
                        return TryConvertLocalOperand(instruction.operand, out index);
                    }
                }

                return false;
            }

            private static bool TryConvertLocalOperand(object operand, out int index)
            {
                index = -1;

                if (operand is LocalBuilder)
                {
                    index = ((LocalBuilder)operand).LocalIndex;
                    return true;
                }

                if (operand is int)
                {
                    index = (int)operand;
                    return true;
                }

                if (operand is byte)
                {
                    index = (byte)operand;
                    return true;
                }

                if (operand is short)
                {
                    index = (short)operand;
                    return true;
                }

                return false;
            }

            private static bool IsBranchFalse(CodeInstruction instruction)
            {
                if (instruction == null)
                    return false;

                return instruction.opcode == OpCodes.Brfalse
                    || instruction.opcode == OpCodes.Brfalse_S;
            }

            private static bool TryFindCharacterIndexLocalBeforeIsVisible(
                List<CodeInstruction> codes,
                int isVisibleInstructionIndex,
                out int characterIndexLocal)
            {
                characterIndexLocal = -1;

                // GenerateTextMesh 1.4.0 的实际访问形态为：
                //
                //   ldloc characterInfos
                //   ldloc i
                //   ldelem / ldelema TMP_CharacterInfo
                //   ldfld isVisible
                //
                // 找到直接给数组索引使用的那个 local。
                for (int p = isVisibleInstructionIndex - 1;
                     p >= 0 && p >= isVisibleInstructionIndex - 8;
                     p--)
                {
                    CodeInstruction current = codes[p];
                    if (current == null)
                        continue;

                    if (current.opcode == OpCodes.Ldelem
                        || current.opcode == OpCodes.Ldelema)
                    {
                        if (current.operand is Type
                            && (Type)current.operand != typeof(TMP_CharacterInfo))
                            continue;

                        if (p - 1 >= 0)
                        {
                            int candidate;
                            if (TryGetLoadLocal(codes[p - 1], out candidate))
                            {
                                characterIndexLocal = candidate;
                                return true;
                            }
                        }
                    }
                }

                return false;
            }

            private static CodeInstruction MakeLoadLocal(int index)
            {
                switch (index)
                {
                    case 0: return new CodeInstruction(OpCodes.Ldloc_0);
                    case 1: return new CodeInstruction(OpCodes.Ldloc_1);
                    case 2: return new CodeInstruction(OpCodes.Ldloc_2);
                    case 3: return new CodeInstruction(OpCodes.Ldloc_3);
                    default:
                        if (index <= byte.MaxValue)
                            return new CodeInstruction(OpCodes.Ldloc_S, (byte)index);
                        return new CodeInstruction(OpCodes.Ldloc, index);
                }
            }

            private static CodeInstruction MakeStoreLocal(int index)
            {
                switch (index)
                {
                    case 0: return new CodeInstruction(OpCodes.Stloc_0);
                    case 1: return new CodeInstruction(OpCodes.Stloc_1);
                    case 2: return new CodeInstruction(OpCodes.Stloc_2);
                    case 3: return new CodeInstruction(OpCodes.Stloc_3);
                    default:
                        if (index <= byte.MaxValue)
                            return new CodeInstruction(OpCodes.Stloc_S, (byte)index);
                        return new CodeInstruction(OpCodes.Stloc, index);
                }
            }
        }

        // ==============================
        // Harmony 补丁
        // ==============================

        /// <summary>
        /// 拦截 UnityEngine.UI.Text.set_font，在字体被设置后强制应用自定义字体。
        /// </summary>
        [HarmonyPatch(typeof(UnityEngine.UI.Text), "set_font")]
        [HarmonyPriority(Priority.Last)]   // 确保最后执行，覆盖其他插件
        private static class UITextSetFontPatch
        {
            private static void Postfix(UnityEngine.UI.Text __instance)
            {
                if (Instance == null || dynamicFont == null || applyingUIFont)
                    return;
                // 在原始 setter 执行后，检查并修正字体。插件自身赋值由 applyingUIFont 阻止重入。
                Instance.ApplyFontToUIText(__instance);
            }
        }

        /// <summary>
        /// 拦截 UnityEngine.UI.Text.set_text，在动态文本更新时重新评估字体。
        /// 绝不修改 __instance.text，仅在文本变化后重新应用自定义字体。
        /// </summary>
        [HarmonyPatch(typeof(UnityEngine.UI.Text), "set_text")]
        [HarmonyPriority(Priority.Last)]
        private static class UITextSetTextPatch
        {
            private static void Postfix(UnityEngine.UI.Text __instance)
            {
                if (Instance == null || dynamicFont == null || applyingUIFont || __instance == null)
                    return;
                if (__instance.gameObject == null || !__instance.gameObject.activeInHierarchy)
                    return;
                if (__instance.gameObject.name == "FallbackGlyphRun" || __instance.gameObject.name == "CustomFontRun")
                    return;
                if (__instance.transform.parent != null && __instance.transform.parent.gameObject.name == "__TTFLoader_MixedFontRuns")
                    return;

                Instance.ApplyFontToUIText(__instance);
            }
        }

        /// <summary>
        /// 拦截 UnityEngine.UI.Text.OnEnable，在文本被激活时应用自定义字体。
        /// </summary>
        [HarmonyPatch(typeof(UnityEngine.UI.Text), "OnEnable")]
        [HarmonyPriority(Priority.Last)]
        private static class UITextOnEnablePatch
        {
            private static void Postfix(UnityEngine.UI.Text __instance)
            {
                if (Instance != null)
                    Instance.ApplyFontToUIText(__instance);
            }
        }

        /// <summary>
        /// 拦截 UnityEngine.UI.Text.GetGenerationSettings，仅调整返回的 TextGenerationSettings 结构体副本，
        /// 不修改组件本身属性：
        /// 1) 保护开启 BestFit 的 UI.Text 在行高比偏小的字体（如 Arial 1.15x / JKG-M_3 1.00x）
        ///    回退中文字体（如 Microsoft YaHei 1.32x）时不致撑破 UI 边框；
        /// 2) 当启用自定义 UI.Text 动态字体时，防止固定字号文本框（如 ADVScene 对话框/角色名）被更大行高截断。
        /// 注意：此方法会被高频调用，补丁内保持零分配、零日志。
        /// </summary>
        [HarmonyPatch(typeof(UnityEngine.UI.Text), "GetGenerationSettings", new Type[] { typeof(Vector2) })]
        [HarmonyPriority(Priority.Last)]
        private static class UITextGetGenerationSettingsPatch
        {
            private static void Postfix(UnityEngine.UI.Text __instance, Vector2 extents, ref TextGenerationSettings __result)
            {
                if (__instance == null || __result.font == null)
                    return;

                GameObject go = __instance.gameObject;
                if (go != null)
                {
                    string goName = go.name;
                    if (goName == "FallbackGlyphRun" || goName == "CustomFontRun")
                        return;
                    Transform parent = go.transform.parent;
                    if (parent != null && parent.gameObject != null && parent.gameObject.name == "__TTFLoader_MixedFontRuns")
                        return;
                }

                // 分支 1 — BestFit CJK 安全字号上限保护（无论 dynamicFont 是否为 null 均生效）。
                if (__result.resizeTextForBestFit && extents.y > 0.5f && __result.font.dynamic)
                {
                    int fontPixelSize = __result.font.fontSize;
                    int fontLineHeight = __result.font.lineHeight;
                    float fontRatio = (fontPixelSize > 0 && fontLineHeight > 0)
                        ? ((float)fontLineHeight / (float)fontPixelSize)
                        : 1.0f;

                    if (fontRatio < 1.38f)
                    {
                        int safeMax = Math.Max(__result.resizeTextMinSize, (int)Math.Floor(extents.y / 1.42f));
                        if (safeMax < __result.resizeTextMaxSize)
                        {
                            __result.resizeTextMaxSize = safeMax;

                            string textValue = __instance.text;
                            if (extents.y <= 48f
                                && (string.IsNullOrEmpty(textValue) || (textValue.IndexOf('\n') < 0 && textValue.IndexOf('\r') < 0)))
                            {
                                TextAnchor anchor = __result.textAnchor;
                                if (anchor == TextAnchor.UpperLeft)
                                    __result.textAnchor = TextAnchor.MiddleLeft;
                                else if (anchor == TextAnchor.UpperCenter)
                                    __result.textAnchor = TextAnchor.MiddleCenter;
                                else if (anchor == TextAnchor.UpperRight)
                                    __result.textAnchor = TextAnchor.MiddleRight;
                            }
                        }
                    }
                }

                // 分支 2 — dynamicFont != null 时对非 BestFit 固定高度 UI.Text 的防裁切保护。
                // 运行时 Object.Instantiate 克隆自已替换字体的 UI.Text 不在 originalUIFontByInstanceId 中，
                // 回退使用已观测到的游戏原生行高比（默认 1.0），避免存档确认弹窗等克隆文本框被截断空白。
                if (dynamicFont != null && __result.font == dynamicFont && !__result.resizeTextForBestFit && dynamicFontLineHeightRatio > 0f)
                {
                    float origRatio;
                    Font origFont;
                    if (originalUIFontByInstanceId.TryGetValue(__instance.GetInstanceID(), out origFont)
                        && origFont != null && origFont.fontSize > 0 && origFont.lineHeight > 0)
                    {
                        origRatio = (float)origFont.lineHeight / (float)origFont.fontSize;
                    }
                    else
                    {
                        origRatio = fallbackOriginalUIFontRatio > 0.5f ? fallbackOriginalUIFontRatio : 1.0f;
                    }

                    if (origRatio > 0.5f && dynamicFontLineHeightRatio > origRatio * 1.15f)
                    {
                        __result.lineSpacing *= (origRatio / dynamicFontLineHeightRatio);
                        if (extents.y > 0.5f
                            && __result.verticalOverflow == VerticalWrapMode.Truncate
                            && __result.fontSize * dynamicFontLineHeightRatio > extents.y)
                        {
                            __result.fontSize = Math.Max(1, (int)Math.Floor(extents.y / dynamicFontLineHeightRatio));
                        }
                    }
                }
            }
        }

        /// <summary>
        /// 拦截 TextMeshProUGUI.OnEnable，在 TMP 文本被激活时应用自定义 TMP 字体。
        /// </summary>
        [HarmonyPatch(typeof(TextMeshProUGUI), "OnEnable")]
        [HarmonyPriority(Priority.Last)]
        private static class TMPUGUIOnEnablePatch
        {
            private static void Postfix(TextMeshProUGUI __instance)
            {
                if (Instance != null)
                    Instance.ApplyFontToTMPText(__instance);
            }
        }

        /// <summary>
        /// 拦截 TextMeshPro.OnEnable，在 TMP 文本被激活时应用自定义 TMP 字体。
        /// </summary>
        [HarmonyPatch(typeof(TextMeshPro), "OnEnable")]
        [HarmonyPriority(Priority.Last)]
        private static class TMPOnEnablePatch
        {
            private static void Postfix(TextMeshPro __instance)
            {
                if (Instance != null)
                    Instance.ApplyFontToTMPText(__instance);
            }
        }

        /// <summary>
        /// 拦截 TMP_Text.set_font，在字体被设置后强制应用自定义 TMP 字体。
        /// </summary>
        [HarmonyPatch(typeof(TMP_Text), "set_font")]
        [HarmonyPriority(Priority.Last)]
        private static class TMPTextSetFontPatch
        {
            private static void Postfix(TMP_Text __instance)
            {
                if (Instance == null || dynamicTMPFont == null || applyingTMPFont)
                    return;
                Instance.ApplyFontToTMPText(__instance);
            }
        }

        /// <summary>
        /// 拦截 TMP_Text.set_text，在动态文本更新时补入新字符。
        /// XUnity.AutoTranslator 也会 hook set_text / SetText 异步翻译；这里仅 Postfix，
        /// 绝不修改 __instance.text，保留 U+180E 追踪；只在已激活时应用字体。
        /// </summary>
        [HarmonyPatch(typeof(TMP_Text), "set_text")]
        [HarmonyPriority(Priority.Last)]
        private static class TMPTextSetTextPatch
        {
            private static void Postfix(TMP_Text __instance)
            {
                if (Instance == null || dynamicTMPFont == null || __instance == null || applyingTMPFont)
                    return;

                // 不修改 __instance.text，避免破坏 XUnity 的 U+180E 追踪。
                if (__instance.font != dynamicTMPFont)
                {
                    if (__instance.gameObject != null && __instance.gameObject.activeInHierarchy)
                        Instance.ApplyFontToTMPText(__instance);
                }
                else
                {
                    // 字体已是自定义 TTF：仅把新翻译/新设置的字符提前加入 Atlas。
                    Instance.EnsureCustomTMPCharacters(__instance.text);
                }

                Instance.AdjustHStatusTMPLayoutIfNeeded(__instance, __instance.text);
            }
        }

        /// <summary>
        /// 拦截 TMP_Text.SetText(string, float)，在数字百分比刷新后按格式化后的实际文本同步居中布局。
        /// </summary>
        [HarmonyPatch(typeof(TMP_Text), "SetText", new Type[] { typeof(string), typeof(float) })]
        [HarmonyPriority(Priority.Last)]
        private static class TMPTextSetTextFloatPatch
        {
            private static void Postfix(TMP_Text __instance, string text, float arg0)
            {
                if (Instance == null || dynamicTMPFont == null || __instance == null || applyingTMPFont)
                    return;
                if (string.IsNullOrEmpty(text) || text.IndexOf("{0}", StringComparison.Ordinal) < 0)
                    return;

                string displayText;
                if (string.Equals(text, "{0}", StringComparison.Ordinal))
                    displayText = ((int)arg0).ToString();
                else if (string.Equals(text, "{0}%", StringComparison.Ordinal))
                    displayText = ((int)arg0).ToString() + "%";
                else
                {
                    try
                    {
                        displayText = string.Format(System.Globalization.CultureInfo.InvariantCulture, text, arg0);
                    }
                    catch
                    {
                        displayText = ((int)arg0).ToString();
                    }
                }

                Instance.AdjustHStatusTMPLayoutIfNeeded(__instance, displayText);
            }
        }
    }
}
