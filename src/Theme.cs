using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Microsoft.Win32;

namespace CodexTidy
{
    internal sealed class Theme : INotifyPropertyChanged
    {
        internal static readonly string[] Modes = { "System", "Light", "Dark" };
        internal static readonly string[] Names = { "跟随系统", "浅色", "深色" };
        private static readonly string[,] Colors =
        {
            { "BgWindow", "#F7F8F9", "#121716" },
            { "BgSidebar", "#EEF2EF", "#161D1B" },
            { "BgTopbar", "#FCFDFC", "#19201E" },
            { "BgCard", "#FFFFFF", "#1B2421" },
            { "BgCardElevated", "#F4F6F5", "#25302C" },
            { "BgAccentSubtle", "#EDF5EE", "#1E322B" },
            { "BgHover", "#E5EEE9", "#30423A" },
            { "BgSelected", "#D9E8DE", "#354F43" },
            { "BgInput", "#F5F7F6", "#18201D" },
            { "BgFeedback", "#E5EFE8", "#233D32" },
            { "BorderSubtle", "#D8E1DB", "#35453E" },
            { "BorderStrong", "#729687", "#769888" },
            { "GridLine", "#EBF0ED", "#2D3A34" },
            { "InkPrimary", "#20352D", "#E5ECE9" },
            { "InkSecondary", "#485D52", "#BDCBC4" },
            { "InkMuted", "#596D62", "#A0B2A8" },
            { "AccentPrimary", "#285F54", "#357767" },
            { "AccentHover", "#204F44", "#306959" },
            { "AccentText", "#286453", "#9DD5BC" },
            { "OnAccent", "#FFFFFF", "#FFFFFF" },
            { "StatusCleanBg", "#DFF0E4", "#263E31" },
            { "StatusCleanInk", "#285A3D", "#A5DBB8" },
            { "StatusReviewBg", "#F8EBD4", "#403426" },
            { "StatusReviewInk", "#77501C", "#EAC390" },
            { "StatusKeepBg", "#EAEFED", "#2C3733" },
            { "StatusKeepInk", "#455F54", "#B5C8BE" },
            { "DangerBg", "#FBEDEA", "#432925" },
            { "DangerInk", "#923C33", "#F4AFA5" },
            { "ChatUserBg", "#EAF3EC", "#253D31" },
            { "ChatBotBg", "#F2F4F3", "#2B3532" },
            { "ChartSession", "#387F78", "#65A89D" },
            { "ChartWork", "#8AB6A0", "#8EB29C" },
            { "ChartCache", "#EAB56E", "#CFA367" },
            { "ChartLog", "#A69DC1", "#AB9CBA" },
            { "ChartRuntime", "#839FB9", "#8AA6B8" },
            { "ChartState", "#B8C0C3", "#788B87" },
        };

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr handle, int attribute, ref int value, int size);

        internal static void SetTitleBar(Window window, bool dark)
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
            if (handle == IntPtr.Zero)
                return;
            int value = dark ? 1 : 0;
            // Older Windows 10 builds use attribute 19 for immersive dark mode.
            if (DwmSetWindowAttribute(handle, 20, ref value, sizeof(int)) != 0)
                DwmSetWindowAttribute(handle, 19, ref value, sizeof(int));
        }

        internal static bool SystemDark()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                    return key != null && Object.Equals(key.GetValue("AppsUseLightTheme"), 0);
            }
            catch (Exception) { return false; }
        }

        internal readonly ResourceDictionary Resources = new ResourceDictionary();
        private readonly Dictionary<string, Color[]> colorsByKey = new Dictionary<string, Color[]>();
        private bool dark;

        public Color this[string key] { get { return colorsByKey[key][dark ? 1 : 0]; } }
        public event PropertyChangedEventHandler PropertyChanged;

        internal Theme()
        {
            for (int i = 0; i < Colors.GetLength(0); i++)
            {
                string key = Colors[i, 0];
                colorsByKey.Add(key, new[] { (Color)ColorConverter.ConvertFromString(Colors[i, 1]),
                    (Color)ColorConverter.ConvertFromString(Colors[i, 2]) });
                // Binding keeps WPF from freezing the shared brush when it seals a style.
                var brush = new SolidColorBrush(this[key]);
                BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty,
                    new Binding("[" + key + "]") { Source = this, Mode = BindingMode.OneWay });
                Resources.Add(key, brush);
            }
            // WPF also looks up system brushes when drawing selections and disabled controls.
            Resources[SystemColors.WindowBrushKey] = Resources["BgCard"];
            Resources[SystemColors.WindowTextBrushKey] = Resources["InkPrimary"];
            Resources[SystemColors.ControlBrushKey] = Resources["BgCardElevated"];
            Resources[SystemColors.ControlTextBrushKey] = Resources["InkPrimary"];
            Resources[SystemColors.GrayTextBrushKey] = Resources["InkMuted"];
            Resources[SystemColors.HighlightBrushKey] = Resources["BgSelected"];
            Resources[SystemColors.HighlightTextBrushKey] = Resources["InkPrimary"];
        }

        internal void SetDark(bool value)
        {
            if (dark == value)
                return;
            dark = value;
            var handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs("Item[]"));
        }
    }

    internal sealed partial class Desk
    {
        private bool watchingTheme;
        private bool? appliedDark;
        private readonly Theme palette = new Theme();
        private ComboBox themeChoice;

        private void SetTheme(string mode)
        {
            if (Store.Settings.Theme == mode)
                return;
            string previous = Store.Settings.Theme;
            Store.Settings.Theme = mode;
            try { Store.Save(); }
            catch (Exception ex)
            {
                Store.Settings.Theme = previous;
                Notify("主题设置未保存。" + ex.Message);
            }
            ApplyTheme();
        }

        private void ApplyTheme()
        {
            string mode = Store.Settings.Theme;
            if (mode == "System" && !watchingTheme)
            {
                SystemEvents.UserPreferenceChanged += OnPreferenceChanged;
                watchingTheme = true;
            }
            else if (mode != "System")
                StopWatchingTheme();
            bool dark = mode == "Dark" || (mode == "System" && Theme.SystemDark());
            if (dark != appliedDark)
            {
                palette.SetDark(dark);
                if (!appliedDark.HasValue)
                    Window.Resources.MergedDictionaries.Add(palette.Resources);
                appliedDark = dark;
                Theme.SetTitleBar(Window, dark);
                foreach (Window child in Window.OwnedWindows)
                    Theme.SetTitleBar(child, dark);
            }
            int index = Array.IndexOf(Theme.Modes, mode);
            Part<Button>("ThemeButton").ToolTip = "主题 · " + Theme.Names[index] + "（点击切换到" + Theme.Names[(index + 1) % 3] + "）";
            if (themeChoice != null)
                themeChoice.SelectedIndex = index;
        }

        private void OnPreferenceChanged(object sender, UserPreferenceChangedEventArgs args)
        {
            Window.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (!closingWindow && watchingTheme)
                    ApplyTheme();
            }));
        }

        private void StopWatchingTheme()
        {
            if (watchingTheme)
            {
                SystemEvents.UserPreferenceChanged -= OnPreferenceChanged;
                watchingTheme = false;
            }
        }
    }
}
