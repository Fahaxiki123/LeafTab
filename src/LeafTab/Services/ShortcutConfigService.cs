using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace LeafTab.Services
{
    internal sealed class ShortcutActionDescriptor
    {
        public string ActionId { get; }
        public string GroupKey { get; }
        public string Title { get; }
        public string Description { get; }
        public string DefaultGesture { get; }

        public ShortcutActionDescriptor(
            string actionId,
            string groupKey,
            string title,
            string description,
            string defaultGesture)
        {
            ActionId = actionId;
            GroupKey = groupKey;
            Title = title;
            Description = description;
            DefaultGesture = defaultGesture;
        }
    }

    internal static class ShortcutConfigService
    {
        public const string ActionPasteAsFile = "pasteAsFile";
        public const string ActionOpenTerminal = "openTerminal";
        public const string ActionNewFolder = "newFolder";
        public const string ActionCopyPath = "copyPath";
        public const string ActionFocusSearch = "focusSearch";
        public const string ActionToggleBookmarks = "toggleBookmarks";
        public const string ActionReopenTab = "reopenTab";

        internal const string GroupFiles = "Files";
        internal const string GroupTabs = "Tabs";

        private static readonly ShortcutActionDescriptor[] s_actions =
        {
            new ShortcutActionDescriptor(
                ActionPasteAsFile,
                GroupFiles,
                "剪贴板内容粘贴为文件",
                "在当前文件夹将剪贴板图片（.png）或纯文本（.txt）直接落盘并进入重命名",
                "Ctrl+Shift+S"),
            new ShortcutActionDescriptor(
                ActionOpenTerminal,
                GroupFiles,
                "在此处打开终端",
                "在当前目录快速呼出 Windows Terminal / PowerShell",
                "Ctrl+`"),
            new ShortcutActionDescriptor(
                ActionNewFolder,
                GroupFiles,
                "新建文件夹",
                "在当前目录原子新建文件夹并直接进入行内重命名",
                "Ctrl+Shift+N"),
            new ShortcutActionDescriptor(
                ActionCopyPath,
                GroupFiles,
                "复制选中项路径",
                "将当前选中文件或文件夹的完整路径复制到剪贴板",
                "Ctrl+Shift+C"),
            new ShortcutActionDescriptor(
                ActionFocusSearch,
                GroupTabs,
                "聚焦搜索舱",
                "进入搜索态并在命令栏原地切换单选筛选条（支持 Tab 切类型）",
                "Ctrl+F"),
            new ShortcutActionDescriptor(
                ActionToggleBookmarks,
                GroupTabs,
                "显示 / 隐藏书签栏",
                "切换快捷书签栏显隐状态",
                "Ctrl+Shift+B"),
            new ShortcutActionDescriptor(
                ActionReopenTab,
                GroupTabs,
                "重新打开关闭的标签页",
                "从最近关闭的 20 个标签历史栈中依次恢复",
                "Ctrl+Shift+T")
        };

        private static readonly Dictionary<string, ShortcutActionDescriptor> s_actionById = BuildActionLookup();

        private static Dictionary<string, ShortcutActionDescriptor> BuildActionLookup()
        {
            var map = new Dictionary<string, ShortcutActionDescriptor>(StringComparer.OrdinalIgnoreCase);
            foreach (ShortcutActionDescriptor action in s_actions)
                map[action.ActionId] = action;
            return map;
        }

        public static IReadOnlyList<ShortcutActionDescriptor> GetAllActions() => s_actions;

        public static string GetDefaultGestureText(string actionId) =>
            !string.IsNullOrWhiteSpace(actionId) && s_actionById.TryGetValue(actionId.Trim(), out ShortcutActionDescriptor? desc)
                ? desc.DefaultGesture
                : string.Empty;

        public static string GetActionDisplayName(string actionId) =>
            !string.IsNullOrWhiteSpace(actionId) && s_actionById.TryGetValue(actionId.Trim(), out ShortcutActionDescriptor? desc)
                ? desc.Title
                : (actionId ?? string.Empty);

        public static string GetEffectiveGestureText(string actionId, IReadOnlyDictionary<string, string>? customBindings)
        {
            if (string.IsNullOrWhiteSpace(actionId))
                return string.Empty;

            string trimmedId = actionId.Trim();
            if (TryGetCustomBinding(customBindings, trimmedId, out string? customValue))
            {
                if (string.IsNullOrWhiteSpace(customValue))
                    return string.Empty; // Explicitly disabled

                if (TryParseCanonicalGesture(customValue, out _, out _, out string canonical))
                    return canonical;
            }

            return GetDefaultGestureText(trimmedId);
        }

        public static string? MatchAction(ModifierKeys modifiers, int vk, IReadOnlyDictionary<string, string>? customBindings)
        {
            if ((modifiers & ModifierKeys.Windows) != 0)
                return null;

            if (IsModifierVirtualKey(vk))
                return null;

            ModifierKeys normalizedMods = modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);
            foreach (ShortcutActionDescriptor action in s_actions)
            {
                string effective = GetEffectiveGestureText(action.ActionId, customBindings);
                if (string.IsNullOrEmpty(effective))
                    continue;

                if (TryParseCanonicalGesture(effective, out ModifierKeys actionMods, out int actionVk, out _) &&
                    actionMods == normalizedMods &&
                    actionVk == vk)
                {
                    return action.ActionId;
                }
            }

            return null;
        }

        public static bool TryFormatKeyGesture(ModifierKeys modifiers, Key key, out string canonicalGesture)
        {
            canonicalGesture = string.Empty;

            if ((modifiers & ModifierKeys.Windows) != 0)
                return false;

            if (IsBareModifierOrReservedKey(key))
                return false;

            ModifierKeys normalizedMods = modifiers & (ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt);
            if (!TryMapKeyToCanonicalToken(key, out string keyToken, out bool isFunctionKey))
                return false;

            if (normalizedMods == ModifierKeys.None && !isFunctionKey)
                return false;

            canonicalGesture = BuildCanonicalGesture(normalizedMods, keyToken);
            return true;
        }

        public static bool TryParseCanonicalGesture(
            string? gestureText,
            out ModifierKeys modifiers,
            out int vk,
            out string canonicalGesture)
        {
            modifiers = ModifierKeys.None;
            vk = 0;
            canonicalGesture = string.Empty;

            if (string.IsNullOrWhiteSpace(gestureText))
                return false;

            string[] parts = gestureText!.Split('+');
            ModifierKeys parsedMods = ModifierKeys.None;
            string? keyPart = null;

            for (int i = 0; i < parts.Length; i++)
            {
                string token = parts[i].Trim();
                if (token.Length == 0)
                    return false;

                if (string.Equals(token, "Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Control", StringComparison.OrdinalIgnoreCase))
                {
                    parsedMods |= ModifierKeys.Control;
                    continue;
                }

                if (string.Equals(token, "Shift", StringComparison.OrdinalIgnoreCase))
                {
                    parsedMods |= ModifierKeys.Shift;
                    continue;
                }

                if (string.Equals(token, "Alt", StringComparison.OrdinalIgnoreCase))
                {
                    parsedMods |= ModifierKeys.Alt;
                    continue;
                }

                if (string.Equals(token, "Win", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Windows", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(token, "Meta", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (keyPart != null)
                    return false; // More than one primary key token

                keyPart = token;
            }

            if (keyPart == null)
                return false;

            if (!TryMapTokenToVirtualKey(keyPart, out int mappedVk, out string normalizedKeyToken, out bool isFunctionKey))
                return false;

            if (parsedMods == ModifierKeys.None && !isFunctionKey)
                return false;

            modifiers = parsedMods;
            vk = mappedVk;
            canonicalGesture = BuildCanonicalGesture(parsedMods, normalizedKeyToken);
            return true;
        }

        public static string FormatDisplayGesture(string? gestureText)
        {
            if (string.IsNullOrWhiteSpace(gestureText))
                return string.Empty;

            if (TryParseCanonicalGesture(gestureText, out ModifierKeys mods, out _, out string canonical))
            {
                int lastPlus = canonical.LastIndexOf('+');
                string keyToken = lastPlus >= 0 ? canonical.Substring(lastPlus + 1) : canonical;
                var tokens = new List<string>(4);
                if ((mods & ModifierKeys.Control) != 0) tokens.Add("Ctrl");
                if ((mods & ModifierKeys.Shift) != 0) tokens.Add("Shift");
                if ((mods & ModifierKeys.Alt) != 0) tokens.Add("Alt");
                tokens.Add(keyToken);
                return string.Join(" + ", tokens);
            }

            return gestureText!.Trim();
        }

        public static string? FindConflictingActionId(
            string targetActionId,
            string candidateGesture,
            IReadOnlyDictionary<string, string>? customBindings)
        {
            if (string.IsNullOrWhiteSpace(candidateGesture))
                return null;

            if (!TryParseCanonicalGesture(candidateGesture, out ModifierKeys candMods, out int candVk, out _))
                return null;

            foreach (ShortcutActionDescriptor action in s_actions)
            {
                if (string.Equals(action.ActionId, targetActionId, StringComparison.OrdinalIgnoreCase))
                    continue;

                string existing = GetEffectiveGestureText(action.ActionId, customBindings);
                if (string.IsNullOrEmpty(existing))
                    continue;

                if (TryParseCanonicalGesture(existing, out ModifierKeys existingMods, out int existingVk, out _) &&
                    existingMods == candMods &&
                    existingVk == candVk)
                {
                    return action.ActionId;
                }
            }

            return null;
        }

        private static bool TryGetCustomBinding(
            IReadOnlyDictionary<string, string>? customBindings,
            string actionId,
            out string? value)
        {
            value = null;
            if (customBindings == null || customBindings.Count == 0)
                return false;

            if (customBindings.TryGetValue(actionId, out string? direct))
            {
                value = direct;
                return true;
            }

            foreach (KeyValuePair<string, string> kv in customBindings)
            {
                if (string.Equals(kv.Key, actionId, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }

            return false;
        }

        private static string BuildCanonicalGesture(ModifierKeys mods, string keyToken)
        {
            var tokens = new List<string>(4);
            if ((mods & ModifierKeys.Control) != 0) tokens.Add("Ctrl");
            if ((mods & ModifierKeys.Shift) != 0) tokens.Add("Shift");
            if ((mods & ModifierKeys.Alt) != 0) tokens.Add("Alt");
            tokens.Add(keyToken);
            return string.Join("+", tokens);
        }

        private static bool IsModifierVirtualKey(int vk) =>
            vk == 0x10 || vk == 0x11 || vk == 0x12 || // Shift, Control, Menu
            vk == 0x5B || vk == 0x5C ||               // LWin, RWin
            (vk >= 0xA0 && vk <= 0xA5);               // L/R Shift, Control, Menu

        private static bool IsBareModifierOrReservedKey(Key key)
        {
            switch (key)
            {
                case Key.None:
                case Key.System:
                case Key.DeadCharProcessed:
                case Key.ImeProcessed:
                case Key.LeftShift:
                case Key.RightShift:
                case Key.LeftCtrl:
                case Key.RightCtrl:
                case Key.LeftAlt:
                case Key.RightAlt:
                case Key.LWin:
                case Key.RWin:
                case Key.Apps:
                case Key.Escape:
                case Key.Tab:
                case Key.Return: // Same enum value as Key.Enter
                    return true;
                default:
                    return false;
            }
        }

        private static bool TryMapKeyToCanonicalToken(Key key, out string token, out bool isFunctionKey)
        {
            token = string.Empty;
            isFunctionKey = false;

            if (key >= Key.A && key <= Key.Z)
            {
                token = ((char)('A' + (key - Key.A))).ToString();
                return true;
            }

            if (key >= Key.D0 && key <= Key.D9)
            {
                token = ((char)('0' + (key - Key.D0))).ToString();
                return true;
            }

            if (key >= Key.F1 && key <= Key.F12)
            {
                token = "F" + (1 + (key - Key.F1));
                isFunctionKey = true;
                return true;
            }

            if (key >= Key.NumPad0 && key <= Key.NumPad9)
            {
                token = "Num" + (key - Key.NumPad0);
                return true;
            }

            switch (key)
            {
                case Key.Oem3: token = "`"; return true;
                case Key.OemMinus: token = "-"; return true;
                case Key.OemPlus: token = "="; return true;
                case Key.OemOpenBrackets: token = "["; return true;
                case Key.OemCloseBrackets: token = "]"; return true;
                case Key.Oem5: token = "\\"; return true;
                case Key.Oem1: token = ";"; return true;
                case Key.Oem7: token = "'"; return true;
                case Key.OemComma: token = ","; return true;
                case Key.OemPeriod: token = "."; return true;
                case Key.Oem2: token = "/"; return true;
                case Key.Space: token = "Space"; return true;
                case Key.Insert: token = "Insert"; return true;
                case Key.Home: token = "Home"; return true;
                case Key.End: token = "End"; return true;
                case Key.PageUp: token = "PageUp"; return true;
                case Key.PageDown: token = "PageDown"; return true;
                case Key.Up: token = "Up"; return true;
                case Key.Down: token = "Down"; return true;
                case Key.Left: token = "Left"; return true;
                case Key.Right: token = "Right"; return true;
                case Key.Back: token = "Backspace"; return true;
                case Key.Delete: token = "Delete"; return true;
                default:
                    return false;
            }
        }

        private static bool TryMapTokenToVirtualKey(
            string token,
            out int vk,
            out string normalizedToken,
            out bool isFunctionKey)
        {
            vk = 0;
            normalizedToken = string.Empty;
            isFunctionKey = false;

            if (string.IsNullOrWhiteSpace(token))
                return false;

            string t = token.Trim();

            if (t.Length == 1)
            {
                char ch = char.ToUpperInvariant(t[0]);
                if (ch >= 'A' && ch <= 'Z')
                {
                    vk = ch;
                    normalizedToken = ch.ToString();
                    return true;
                }
                if (ch >= '0' && ch <= '9')
                {
                    vk = ch;
                    normalizedToken = ch.ToString();
                    return true;
                }
                switch (ch)
                {
                    case '`':
                    case '~': vk = 0xC0; normalizedToken = "`"; return true;
                    case '-': vk = 0xBD; normalizedToken = "-"; return true;
                    case '=': vk = 0xBB; normalizedToken = "="; return true;
                    case '[': vk = 0xDB; normalizedToken = "["; return true;
                    case ']': vk = 0xDD; normalizedToken = "]"; return true;
                    case '\\': vk = 0xDC; normalizedToken = "\\"; return true;
                    case ';': vk = 0xBA; normalizedToken = ";"; return true;
                    case '\'': vk = 0xDE; normalizedToken = "'"; return true;
                    case ',': vk = 0xBC; normalizedToken = ","; return true;
                    case '.': vk = 0xBE; normalizedToken = "."; return true;
                    case '/': vk = 0xBF; normalizedToken = "/"; return true;
                }
                return false;
            }

            if ((t[0] == 'F' || t[0] == 'f') && int.TryParse(t.Substring(1), out int fNum) && fNum >= 1 && fNum <= 12)
            {
                vk = 0x70 + (fNum - 1);
                normalizedToken = "F" + fNum;
                isFunctionKey = true;
                return true;
            }

            if (t.StartsWith("Num", StringComparison.OrdinalIgnoreCase) &&
                t.Length == 4 && t[3] >= '0' && t[3] <= '9')
            {
                vk = 0x60 + (t[3] - '0');
                normalizedToken = "Num" + t[3];
                return true;
            }

            if (string.Equals(t, "Oem3", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "OemTilde", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "Backquote", StringComparison.OrdinalIgnoreCase))
            {
                vk = 0xC0; normalizedToken = "`"; return true;
            }

            if (string.Equals(t, "Space", StringComparison.OrdinalIgnoreCase)) { vk = 0x20; normalizedToken = "Space"; return true; }
            if (string.Equals(t, "Insert", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "Ins", StringComparison.OrdinalIgnoreCase)) { vk = 0x2D; normalizedToken = "Insert"; return true; }
            if (string.Equals(t, "Home", StringComparison.OrdinalIgnoreCase)) { vk = 0x24; normalizedToken = "Home"; return true; }
            if (string.Equals(t, "End", StringComparison.OrdinalIgnoreCase)) { vk = 0x23; normalizedToken = "End"; return true; }
            if (string.Equals(t, "PageUp", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "PgUp", StringComparison.OrdinalIgnoreCase)) { vk = 0x21; normalizedToken = "PageUp"; return true; }
            if (string.Equals(t, "PageDown", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "PgDn", StringComparison.OrdinalIgnoreCase)) { vk = 0x22; normalizedToken = "PageDown"; return true; }
            if (string.Equals(t, "Up", StringComparison.OrdinalIgnoreCase)) { vk = 0x26; normalizedToken = "Up"; return true; }
            if (string.Equals(t, "Down", StringComparison.OrdinalIgnoreCase)) { vk = 0x28; normalizedToken = "Down"; return true; }
            if (string.Equals(t, "Left", StringComparison.OrdinalIgnoreCase)) { vk = 0x25; normalizedToken = "Left"; return true; }
            if (string.Equals(t, "Right", StringComparison.OrdinalIgnoreCase)) { vk = 0x27; normalizedToken = "Right"; return true; }
            if (string.Equals(t, "Backspace", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "Back", StringComparison.OrdinalIgnoreCase)) { vk = 0x08; normalizedToken = "Backspace"; return true; }
            if (string.Equals(t, "Delete", StringComparison.OrdinalIgnoreCase) || string.Equals(t, "Del", StringComparison.OrdinalIgnoreCase)) { vk = 0x2E; normalizedToken = "Delete"; return true; }

            return false;
        }
    }
}
