using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

[assembly: AssemblyTitle("拾简 · Codex Tidy")]
[assembly: AssemblyDescription("Local storage manager for Codex")]
[assembly: AssemblyVersion("1.0.0.0")]
namespace CodexTidy
{
    internal static class Program
    {
        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr handle);

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);
        [DllImport("user32.dll")]
        private static extern IntPtr GetLastActivePopup(IntPtr owner);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr handle, int command);

        private static void AllowExistingInstanceToActivate()
        {
            // Pass the launcher's foreground permission to the matching process in this session.
            using (var current = Process.GetCurrentProcess())
            {
                foreach (var other in Process.GetProcessesByName(current.ProcessName))
                {
                    using (other)
                    {
                        try
                        {
                            if (other.Id != current.Id && other.SessionId == current.SessionId &&
                                Paths.Comparer.Equals(other.MainModule.FileName, current.MainModule.FileName))
                                AllowSetForegroundWindow(other.Id);
                        }
                        catch (System.ComponentModel.Win32Exception) { }
                        catch (InvalidOperationException) { }
                    }
                }
            }
        }

        private static void Activate(Window main)
        {
            if (!main.IsVisible)
                return;
            var handle = new System.Windows.Interop.WindowInteropHelper(main).Handle;
            if (main.WindowState == WindowState.Minimized)
                ShowWindow(handle, 9); // SW_RESTORE preserves the previous maximized state.
            // Restoring an owner can reset its Win32 last-active popup to itself.
            // Walk WPF owners first, then resolve native dialogs such as the folder picker.
            var targetWindow = main;
            Window child;
            while ((child = targetWindow.OwnedWindows.Cast<Window>().LastOrDefault(w => w.IsVisible)) != null)
                targetWindow = child;
            handle = new System.Windows.Interop.WindowInteropHelper(targetWindow).Handle;
            var popup = GetLastActivePopup(handle);
            SetForegroundWindow(IsWindowVisible(popup) ? popup : handle);
        }

        internal static void ConfigurePaths()
        {
            AppContext.SetSwitch("Switch.System.IO.UseLegacyPathHandling", false);
            AppContext.SetSwitch("Switch.System.IO.BlockLongPaths", false);
        }

        [STAThread]
        public static void Main()
        {
            ConfigurePaths();
            bool owner;
            string sid = WindowsIdentity.GetCurrent().User.Value;
            // Create the event before electing the owner. An early signal survives startup.
            using (var activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CodexTidy-Activate-" + sid))
            using (var mutex = new Mutex(true, @"Local\CodexTidy-" + sid, out owner))
            {
                if (!owner)
                {
                    AllowExistingInstanceToActivate();
                    activate.Set();
                    return;
                }

                try
                {
                    var app = new Application();
                    var store = new Store(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexTidy"));
                    var desk = new Desk(store, Discovery.Sources(store));
                    desk.Window.ContentRendered += delegate
                    {
                        desk.Start();
                    };
                    using (var stop = new ManualResetEvent(false))
                    {
                        var listener = new Thread(delegate()
                        {
                            var handles = new WaitHandle[] { stop, activate };
                            while (WaitHandle.WaitAny(handles) == 1)
                                desk.Window.Dispatcher.BeginInvoke(new Action(() => Activate(desk.Window)));
                        });
                        listener.IsBackground = true;
                        listener.Start();
                        try { app.Run(desk.Window); }
                        finally
                        {
                            stop.Set();
                            listener.Join();
                        }
                    }
                }
                catch (Exception e)
                {
                    MessageBox.Show(e.Message, "拾简无法启动", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    internal sealed partial class Desk
    {
        public readonly Window Window;
        internal Store Store;
        internal List<Source> Sources;
        private readonly Vault vault;
        internal ScanResult Data = new ScanResult();
        internal List<StoredItem> Stored = new List<StoredItem>();
        private readonly Dictionary<string, Button> nav = new Dictionary<string, Button>();
        private readonly Dictionary<string, Border> navBadges = new Dictionary<string, Border>();
        private bool wasMaximized, scopeChanged;
        private static readonly string[] Views =
        {
            "空间概览",
            "文件浏览",
            "会话资料库",
            "整理建议",
            "暂存箱",
            "扫描范围"
        };
        private static readonly string[] NavIcons =
        {
            "home",
            "files",
            "sessions",
            "advice",
            "vault",
            "scope"
        };
        private const string Home = "空间概览", Files = "文件浏览", Chats = "会话资料库", AdvicePage = "整理建议", BinPage = "暂存箱", Scope = "扫描范围";
        internal string View = Home;
        private CancellationTokenSource scanToken;
        private bool operating, started, silentSearch, closingWindow;
        private string progressText = "";
        private readonly DispatcherTimer typing = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(160)
        };
        private TextBox SearchBox
        {
            get
            {
                return Part<TextBox>("Search");
            }
        }

        private bool Busy
        {
            get
            {
                return operating || scanToken != null;
            }
        }

        internal T Part<T>(string name)
            where T : FrameworkElement
        {
            return (T)Window.FindName(name);
        }

        public Desk(Store store, List<Source> sources)
        {
            Store = store;
            Sources = sources;
            vault = new Vault(store);
            sort = store.Settings.Sort;
            var assembly = Assembly.GetExecutingAssembly();
            using (var f = assembly.GetManifestResourceStream("CodexTidy.Window.xaml"))
                Window = (Window)XamlReader.Load(f);
            using (var f = assembly.GetManifestResourceStream("CodexTidy.app.ico"))
                Window.Icon = BitmapFrame.Create(f, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var area = SystemParameters.WorkArea;
            Window.MinWidth = Math.Min(Window.MinWidth, area.Width);
            Window.MinHeight = Math.Min(Window.MinHeight, area.Height);
            Window.Width = Math.Min(store.Settings.WindowWidth, area.Width);
            Window.Height = Math.Min(store.Settings.WindowHeight, area.Height);
            wasMaximized = store.Settings.WindowMaximized;
            if (wasMaximized)
                Window.WindowState = WindowState.Maximized;
            Window.StateChanged += delegate
            {
                if (Window.WindowState != WindowState.Minimized)
                    wasMaximized = Window.WindowState == WindowState.Maximized;
            };
            Window.SourceInitialized += delegate { Theme.SetTitleBar(Window, appliedDark == true); };
            ApplyTheme();
            Part<Button>("ThemeButton").Click += delegate
            {
                int index = Array.IndexOf(Theme.Modes, Store.Settings.Theme);
                SetTheme(Theme.Modes[(index + 1) % Theme.Modes.Length]);
            };
            Part<Button>("ClearSearch").Click += delegate { SearchBox.Clear(); SearchBox.Focus(); };
            var navigation = Part<StackPanel>("Navigation");
            for (int i = 0; i < Views.Length; i++)
            {
                string page = Views[i];
                if (i == 0 || i == 4)
                {
                    var name = UI.Text(i == 0 ? "工作台" : "管理", 11, UI.Muted, true);
                    name.Margin = new Thickness(13, i == 0 ? 0 : 24, 0, 6);
                    navigation.Children.Add(name);
                }

                var b = UI.Button(Window, page, () => Go(page, clearSearch: !IsListPage(View) || !IsListPage(page)), "Nav");
                var line = UI.Columns(1, 0);
                UI.Put(line, UI.Inline(UI.Icon(NavIcons[i], 18, UI.Accent), UI.Caption(page, 14)));
                if (page == AdvicePage || page == BinPage)
                {
                    var badge = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(6, 2, 6, 2),
                        VerticalAlignment = VerticalAlignment.Center, Child = UI.Text("", 10, UI.Accent, true) }.Surface("BgAccentSubtle");
                    navBadges.Add(page, badge);
                    UI.Put(line, badge, 1);
                }
                b.Content = line;
                navigation.Children.Add(b);
                nav[page] = b;
            }

            inspectorTimer.Tick += delegate
            {
                inspectorTimer.Stop();
                RefreshInspector();
            };
            typing.Tick += delegate
            {
                typing.Stop();
                if (View == Home || View == Scope)
                    Go(Files, false);
                else
                    ApplyQuery();
            };
            SearchBox.TextChanged += delegate
            {
                Part<TextBlock>("SearchHint").Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
                Part<Button>("ClearSearch").Visibility = SearchBox.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                Part<TextBlock>("SearchShortcut").Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (!silentSearch)
                {
                    typing.Stop();
                    typing.Start();
                }
            };
            Window.PreviewKeyDown += delegate (object sender, KeyEventArgs e)
            {
                if ((e.Key == Key.System ? e.SystemKey : e.Key) == Key.P && Keyboard.Modifiers == ModifierKeys.Alt && inspector != null)
                {
                    SetInspector(!Store.Settings.ShowInspector);
                    e.Handled = true;
                }
                if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                    e.Handled = true;
                }

                if (e.Key == Key.F5 && !Busy)
                {
                    StartScan();
                    e.Handled = true;
                }

                if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin)
                {
                    SearchBox.Clear();
                    Window.Focus();
                    e.Handled = true;
                }
            };
            Part<Button>("ScanButton").Click += delegate
            {
                if (scanToken != null)
                    scanToken.Cancel();
                else if (!operating)
                    StartScan();
            };
            Part<Button>("DismissFeedback").Click += delegate
            {
                Part<Border>("FeedbackBar").Visibility = Visibility.Collapsed;
            };
            Part<Button>("FeedbackLink").Click += delegate
            {
                Go(BinPage);
            };
            Window.Closing += delegate (object sender, System.ComponentModel.CancelEventArgs e)
            {
                if (operating)
                {
                    e.Cancel = true;
                    Notify("正在处理文件，完成后可关闭窗口。");
                }
                else
                {
                    closingWindow = true;
                    StopWatchingTheme();
                    var bounds = Window.RestoreBounds;
                    Store.Settings.WindowWidth = bounds.IsEmpty ? Window.Width : bounds.Width;
                    Store.Settings.WindowHeight = bounds.IsEmpty ? Window.Height : bounds.Height;
                    Store.Settings.WindowMaximized = wasMaximized;
                    try { Store.Save(); }
                    catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ex.Message); }
                    ++requestVersion;
                    if (scanToken != null)
                        scanToken.Cancel();
                    InvalidateInspector();
                    previewClients.Dispose();
                    inspector = null;
                    typing.Stop();
                }
            };
            Render();
        }

        public void Start()
        {
            if (!started)
            {
                started = true;
                StartScan();
            }
        }

        private async void StartScan()
        {
            if (Busy)
                return;
            var current = new CancellationTokenSource();
            scanToken = current;
            progressText = "正在读取扫描范围…";
            Render();
            try
            {
                var progress = new Progress<string>(s =>
                {
                    if (scanToken == current)
                    {
                        progressText = s;
                        Part<TextBlock>("SideStatus").Text = s;
                    }
                });
                var snapshot = await Task.Run(() => Scanner.Run(Sources, Store, progress, current.Token));
                var saved = await Task.Run(() => vault.List(Sources, snapshot.Notices));
                current.Token.ThrowIfCancellationRequested();
                scopeChanged = false;
                LoadSnapshot(snapshot, saved);
            }
            catch (OperationCanceledException)
            {
                Notify(Data.Finished == default(DateTime) ? "扫描已取消。点击「重新扫描」可以再试。" : "已取消，仍显示上一次完整扫描的结果。");
            }
            catch (Exception ex)
            {
                Notify("扫描未完成。" + ex.Message);
            }
            finally
            {
                scanToken = null;
                current.Dispose();
                Render();
            }
        }

        internal void LoadSnapshot(ScanResult data, List<StoredItem> stored)
        {
            Data = data;
            Stored = stored;
            selection.Clear();
            Recount();
            Render();
        }

        private static bool IsListPage(string page)
        {
            return page != Home && page != Scope;
        }

        private void Go(string page, bool clearSearch = true, string criterion = "全部", string folder = null, Entry reveal = null)
        {
            typing.Stop();
            if (clearSearch)
            {
                silentSearch = true;
                SearchBox.Clear();
                silentSearch = false;
            }

            View = page;
            filter = criterion;
            projectFilter = null;
            folderFilter = folder;
            pageNumber = 0;
            selection.Clear();
            Render(reveal);
        }

        private void Drill(string page, string value, string folder = null)
        {
            Go(page, true, value, folder);
        }

        private void Render(Entry reveal = null)
        {
            if (closingWindow)
                return;
            InvalidateInspector();
            inspector = null;
            explicitRow = preferChecked = false;
            themeChoice = null;
            foreach (var pair in nav)
            {
                if (pair.Key == View)
                    pair.Value.SetResourceReference(Control.BackgroundProperty, "BgSelected");
                else
                    pair.Value.ClearValue(Control.BackgroundProperty);
                Border badge;
                if (navBadges.TryGetValue(pair.Key, out badge))
                    badge.Surface(pair.Key == View ? "BgCard" : "BgSelected");
                pair.Value.FontWeight = pair.Key == View ? FontWeights.SemiBold : FontWeights.Normal;
            }

            Part<TextBlock>("Breadcrumb").Text = View;
            UpdateShell();
            FrameworkElement body = View == Home ? Overview() : View == Scope ? ScopePage() : TablePage(reveal);
            Part<ContentControl>("PageBody").Content = body;
        }

        private void UpdateShell()
        {
            UpdateBadge(AdvicePage, cleanCount + reviewCount > 0, Labels.Count(cleanCount + reviewCount));
            UpdateBadge(BinPage, Stored.Count > 0, Labels.Size(Stored.Sum(i => i.Meta.Size)));
            Part<Button>("ThemeButton").IsEnabled = !operating;
            var scan = Part<Button>("ScanButton");
            string label = scanToken != null ? "取消扫描" : "重新扫描";
            scan.Content = UI.Inline(UI.Icon("scan", 15, UI.Accent), UI.Caption(label, 12));
            scan.IsEnabled = !operating;
            AutomationProperties.SetName(scan, label);
            Part<TextBlock>("SideStatus").Text = Busy ? progressText : Data.Finished == default(DateTime) ? "等待扫描" : Labels.Count(fileCount) + " 个文件已索引";
        }

        private void UpdateBadge(string page, bool show, string text)
        {
            var badge = navBadges[page];
            badge.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            ((TextBlock)badge.Child).Text = text;
        }

        private void Notify(string msg, bool showBin = false)
        {
            Part<TextBlock>("Feedback").Text = msg;
            Part<Border>("FeedbackBar").Visibility = Visibility.Visible;
            Part<Button>("FeedbackLink").Visibility = showBin ? Visibility.Visible : Visibility.Collapsed;
        }

        private FrameworkElement Heading(string title, string sub, TextBlock subtitle = null)
        {
            var sp = new StackPanel
            {
                Margin = new Thickness(0, 0, 0, 18)
            };
            sp.Children.Add(UI.Text(title, 30, UI.Ink, true));
            var t = subtitle ?? UI.Wrap(sub, 12);
            t.Text = sub;
            t.Margin = new Thickness(1, 5, 0, 0);
            sp.Children.Add(t);
            return sp;
        }

        private string ScanCaption()
        {
            if (scanToken != null)
                return "正在扫描本地数据，完成后将更新统计。";
            if (Data.Finished == default(DateTime))
                return "扫描后可查看各类文件的占用。";
            return "上次扫描 " + Labels.When(Data.Finished) + "   ·   " + Data.VisitedSources + " 个数据来源";
        }
    }
}
