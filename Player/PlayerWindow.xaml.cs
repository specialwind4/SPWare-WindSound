using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SPWare.VirtualSoundCanvas.Config;
using SPWare.VirtualSoundCanvas.Midi;

namespace SPWare.VirtualSoundCanvas.Player
{
    public sealed class PlaylistItem : INotifyPropertyChanged
    {
        private string _no = "", _time = "", _mode = "";
        private bool _current;
        private static int _orderSeq;
        /// <summary>목록에 더한 차례(머리글 [#]로 정렬하면 이 순서로 돌아간다).</summary>
        public int Order { get; } = System.Threading.Interlocked.Increment(ref _orderSeq);
        public string Path { get; init; } = "";
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";

        /// <summary>곡 길이(초)와 모드를 읽어 왔는가 / 읽어 온 길이(읽을 수 없는 파일은 0).</summary>
        public bool InfoLoaded { get; private set; }
        public double Duration { get; private set; }

        public string No { get => _no; set { if (_no != value) { _no = value; Raise(nameof(No)); } } }
        public string TimeText { get => _time; private set { if (_time != value) { _time = value; Raise(nameof(TimeText)); } } }
        public string ModeText { get => _mode; private set { if (_mode != value) { _mode = value; Raise(nameof(ModeText)); } } }
        public bool IsCurrent { get => _current; set { if (_current != value) { _current = value; Raise(nameof(IsCurrent)); } } }

        public void SetInfo(double duration, string mode, string timeText)
        {
            InfoLoaded = true; Duration = duration; ModeText = mode; TimeText = timeText;
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>MIDI 파일 플레이어 창. 소리는 앱 안의 소리 모듈(가상 MIDI 입력과 같은 경로)이나 시스템 MIDI 출력 장치로 낸다.</summary>
    public partial class PlayerWindow : Window
    {
        private static readonly string[] Extensions = { ".mid", ".midi", ".kar", ".rmi" };
        private const string InternalOutput = "";

        private readonly AppSettings _settings;
        private readonly Func<string, IMidiOutput?> _outputFactory;
        private readonly Func<System.Threading.Tasks.Task> _ensureStarted;
        private readonly Action _recordToggle;
        private readonly Func<bool> _isRecording;
        private readonly Func<string, string> _tr;

        private readonly MidiFilePlayer _player = new();
        private readonly ObservableCollection<PlaylistItem> _items = new();
        private readonly DispatcherTimer _timer;
        private int _current = -1;
        private int _repeat;                 // 0 없음, 1 전체, 2 한 곡
        private string _outputName = InternalOutput;
        private string? _outputProblem;
        private bool _forceClose;
        private Popup? _menu;

        public PlayerWindow(AppSettings settings, Func<string, IMidiOutput?> outputFactory, Func<System.Threading.Tasks.Task> ensureStarted,
            Action recordToggle, Func<bool> isRecording, Func<string, string> tr)
        {
            _settings = settings;
            _outputFactory = outputFactory;
            _ensureStarted = ensureStarted;
            _recordToggle = recordToggle;
            _isRecording = isRecording;
            _tr = tr;

            InitializeComponent();
            Title = _tr(Title);   // 제목 표시줄(영어판은 번역)
            Keys.Held = _player.Held;
            Meters.Levels = _player.ChannelLevel;
            PlayList.ItemsSource = _items;

            // 위치 슬라이더: 끄는 동안은 시간 표시만 바꾸고, 놓으면 그 위치로 옮긴다.
            SeekBar.Committed += v => { var s = _player.Sequence; if (s != null) _player.Seek(v * s.Duration); };
            TempoSlider.Dragging += OnTempoChanged;
            TempoSlider.Committed += OnTempoChanged;
            VolumeSlider.Dragging += OnVolumeChanged;
            VolumeSlider.Committed += OnVolumeChanged;

            _player.Finished += () => Dispatcher.BeginInvoke(new Action(OnSongFinished));

            // 저장된 상태 되살리기
            _repeat = Math.Clamp(settings.PlayerRepeat, 0, 2);
            UpdateRepeatButton();
            VolumeSlider.Value = Math.Clamp(settings.PlayerVolume, 0, 100);
            _player.Master = VolumeSlider.Value / 100.0;
            VolumeLabel.Text = _tr("음량") + $" {VolumeSlider.Value:0}%";
            TempoLabel.Text = _tr("템포") + " 100%";
            foreach (var path in settings.PlayerPlaylist)
                if (File.Exists(path)) _items.Add(new PlaylistItem { Path = path });
            if (settings.PlayerIndex >= 0 && settings.PlayerIndex < _items.Count) _current = settings.PlayerIndex;
            RefreshList();
            StartInfoScan();
            _listHeight = Math.Clamp(settings.PlayerListHeight, MinListHeight, 2000);
            _listVisible = settings.PlayerListVisible;
            _compact = settings.PlayerCompact;
            ApplyLayout();
            ApplyOutput(settings.PlayerOutputDevice);
            ShowIdle();

            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += (_, _) => OnTick();
            IsVisibleChanged += (_, _) => _timer.IsEnabled = IsVisible;
            // 직접 그린 타이틀바(WindowStyle=None)라서 제목 줄 더블클릭 / Win+위쪽 화살표로 최대화되면 작업 표시줄을 덮는다 -> 막는다.
            SourceInitialized += (_, _) =>
                ((System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this)).AddHook(WndProc);
            Loaded += (_, _) => FitHeight();
            StateChanged += (_, _) => { if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal; };

            Drop += OnDropFiles;
            DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        }

        // ------------------------------------------------------------------ 외부에서 쓰는 것

        public bool IsPlaying => _player.State == PlayState.Playing;

        /// <summary>지금 출력이 앱 안의 소리 모듈인가(아니면 시스템 MIDI 장치).</summary>
        public bool UsesInternalOutput => _outputName == InternalOutput;

        /// <summary>이 창을 닫고 재생을 끝낸다(앱 종료 때).</summary>
        public void ForceClose()
        {
            _forceClose = true;
            _infoGen++;                // 목록 정보 읽기 중단
            _timer.Stop();
            SaveState();
            try { _player.Dispose(); } catch { }
            Close();
        }

        public void SaveState()
        {
            _settings.PlayerPlaylist = _items.Select(i => i.Path).Take(2000).ToList();
            _settings.PlayerIndex = _current;
            _settings.PlayerVolume = (int)Math.Round(VolumeSlider.Value);
            _settings.PlayerRepeat = _repeat;
            _settings.PlayerOutputDevice = _outputName;
            _settings.PlayerListVisible = _listVisible;
            _settings.PlayerCompact = _compact;
            _settings.PlayerListHeight = _listHeight;
            if (IsLoaded && WindowState == WindowState.Normal) { _settings.PlayerLeft = Left; _settings.PlayerTop = Top; }
        }

        private const int WM_NCLBUTTONDBLCLK = 0x00A3;
        private const int WM_EXITSIZEMOVE = 0x0232;

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCLBUTTONDBLCLK) handled = true;   // 제목 줄 더블클릭 최대화 막기
            else if (msg == WM_EXITSIZEMOVE && !_compact && _listVisible && ListPanel.ActualHeight >= MinListHeight)
                _listHeight = ListPanel.ActualHeight;       // 사용자가 창을 끌어 늘이고 놓았다: 그 높이가 목록 높이
            return IntPtr.Zero;
        }

        private void OnCloseClick(object sender, RoutedEventArgs e) => Close();   // OnClosing이 숨기기만 한다

        /// <summary>X를 눌러도 없애지 않고 숨긴다(재생은 계속된다).</summary>
        protected override void OnClosing(CancelEventArgs e)
        {
            if (!_forceClose) { e.Cancel = true; Hide(); return; }
            base.OnClosing(e);
        }

        // ------------------------------------------------------------------ 출력 장치

        private void ApplyOutput(string name)
        {
            _outputProblem = null;
            IMidiOutput? output = null;
            try { output = _outputFactory(name); } catch { output = null; }
            if (output == null && name != InternalOutput)
            {
                _outputProblem = _tr("출력 장치를 열 수 없어 내장 소리 모듈로 돌아왔습니다") + ": " + name;
                name = InternalOutput;
                try { output = _outputFactory(name); } catch { output = null; }
            }
            _outputName = name;
            _player.SetOutput(output);
            UpdateOutText();
        }

        private void UpdateOutText()
        {
            string target = _outputName == InternalOutput ? _tr("내장 소리 모듈") : _outputName;
            OutText.Text = _outputProblem ?? (_tr("출력") + ": " + target);
            OutText.Foreground = new SolidColorBrush(_outputProblem != null ? Color.FromRgb(0xE0, 0x9A, 0x5A) :
                _outputName == InternalOutput ? Color.FromRgb(0x8F, 0xD1, 0x8F) : Color.FromRgb(0x8F, 0xB4, 0xE8));
        }

        private void OnOutputClick(object sender, RoutedEventArgs e)
        {
            var items = new List<(string? text, bool check, Action? act)>
            {
                (_tr("내장 소리 모듈"), _outputName == InternalOutput, () => ApplyOutput(InternalOutput)),
                (null, false, null),
            };
            string[] devices;
            try { devices = RawMidiOut.ListDevices(); } catch { devices = Array.Empty<string>(); }
            if (devices.Length == 0) items.Add((_tr("(MIDI 출력 장치 없음)"), false, null));
            foreach (var d in devices.Distinct())
            {
                string name = d;
                items.Add((name, _outputName == name, () => ApplyOutput(name)));
            }
            ShowMenu((FrameworkElement)sender, items);
        }

        // ------------------------------------------------------------------ 메뉴(어두운 팝업)

        private void ShowMenu(FrameworkElement anchor, IList<(string? text, bool check, Action? act)> items,
            double scrollHeight = 0, PlacementMode placement = PlacementMode.Right)
        {
            if (_menu != null) { _menu.IsOpen = false; _menu = null; }
            // 팝업은 위치 기준 단추의 글꼴(아이콘 글꼴)을 물려받으므로 글꼴을 직접 정한다.
            var stack = new StackPanel { MinWidth = 190 };
            System.Windows.Documents.TextElement.SetFontFamily(stack, new FontFamily("Segoe UI"));
            System.Windows.Documents.TextElement.SetFontSize(stack, 13);
            var popup = new Popup
            {
                PlacementTarget = anchor, Placement = placement, StaysOpen = false, AllowsTransparency = false,
                PopupAnimation = PopupAnimation.None,
                Child = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x22)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0x3C, 0x3C, 0x48)),
                    BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(4),
                    Child = stack,
                },
            };
            foreach (var (text, check, act) in items)
            {
                if (text == null)
                {
                    stack.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromRgb(0x34, 0x34, 0x3F)), Margin = new Thickness(4, 4, 4, 4) });
                    continue;
                }
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                grid.Children.Add(new TextBlock { Text = check ? "✓" : "", Foreground = new SolidColorBrush(Color.FromRgb(0x90, 0x89, 0xFF)), VerticalAlignment = VerticalAlignment.Center });
                var label = new TextBlock
                {
                    Text = text, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = new SolidColorBrush(act == null ? Color.FromRgb(0x7A, 0x7A, 0x88) : Color.FromRgb(0xE8, 0xE8, 0xED)),
                };
                Grid.SetColumn(label, 1);
                grid.Children.Add(label);
                var button = new Button { Style = (Style)FindResource("MenuItemButton"), Content = grid, IsEnabled = act != null };
                if (act != null)
                    button.Click += (_, _) => { popup.IsOpen = false; act(); };
                stack.Children.Add(button);
            }
            if (scrollHeight > 0)
            {
                // 항목이 많은 메뉴(128개 음색)는 스크롤한다. 지금 고른 항목이 보이게 연다.
                var border = (Border)popup.Child;
                border.Child = new ScrollViewer { Content = stack, MaxHeight = scrollHeight, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                popup.Opened += (_, _) =>
                {
                    foreach (var child in stack.Children)
                        if (child is Button b && b.Content is Grid g && g.Children[0] is TextBlock t && t.Text == "\u2713") { b.BringIntoView(); break; }
                };
            }
            _menu = popup;
            popup.IsOpen = true;
        }

        private void OnMenuClick(object sender, RoutedEventArgs e)
        {
            ShowMenu((FrameworkElement)sender, new List<(string? text, bool check, Action? act)>
            {
                (_tr("파일 열기") + "...", false, OpenFiles),
                (_tr("폴더 열기") + "...", false, OpenFolder),
                (null, false, null),
                (_tr("간략 보기"), _compact, () => SetCompact(!_compact)),
                (_tr("재생 목록 보기"), _listVisible && !_compact, () => SetListVisible(!(_listVisible && !_compact))),
                (_tr("재생 목록 비우기"), false, ClearList),
            });
        }

        // ------------------------------------------------------------------ 재생 목록

        private static bool IsMidiFile(string path) => Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        private static IEnumerable<string> ExpandPaths(IEnumerable<string> paths)
        {
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                {
                    IEnumerable<string> files;
                    try { files = Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories).Where(IsMidiFile).ToList(); }
                    catch { continue; }
                    foreach (var f in files.OrderBy(f => f, new NaturalComparer())) yield return f;
                }
                else if (File.Exists(p) && IsMidiFile(p)) yield return p;
            }
        }

        /// <summary>목록에 더한다. 처음 더한 곡의 번호를 돌려준다(없으면 -1).</summary>
        private int AddPaths(IEnumerable<string> paths)
        {
            int first = -1;
            foreach (var p in ExpandPaths(paths))
            {
                if (first < 0) first = _items.Count;
                _items.Add(new PlaylistItem { Path = p });
            }
            RefreshList();
            if (first >= 0) { if (!_compact) SetListVisible(true); StartInfoScan(); }   // 곡을 더하면 목록을 보여 준다(숨겨 둔 채로는 더한 곡이 보이지 않는다)
            return first;
        }

        private void RefreshList()
        {
            for (int i = 0; i < _items.Count; i++)
            {
                _items[i].No = (i == _current ? "▶ " : "") + (i + 1);
                _items[i].IsCurrent = i == _current;
            }
            UpdateHeaders();
        }

        private static string KindName(MidiKind kind) => kind switch
        {
            MidiKind.GmGs => "GM/GS", MidiKind.Mt32 => "SPE3", MidiKind.Cm32 => "SPE3L", _ => "GM?",
        };

        private static string FmtHms(double t)
        {
            int s = (int)Math.Max(0, t);
            return $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}";
        }

        /// <summary>표의 머리글: 곡 수와 지금까지 읽은 곡들의 전체 길이.</summary>
        private void UpdateHeaders()
        {
            string Arrow(GridViewColumn c) => _sortCol == c ? (_sortAsc ? " ▲" : " ▼") : "";
            ColNo.Header = "#" + Arrow(ColNo);
            ColTitle.Header = _tr("제목") + $" ({_items.Count})" + Arrow(ColTitle);
            ColFolder.Header = _tr("폴더") + Arrow(ColFolder);
            double total = 0;
            foreach (var it in _items) total += it.Duration;
            ColTime.Header = _tr("시간") + (total > 0 ? $" ({FmtHms(total)})" : "") + Arrow(ColTime);
            ColMode.Header = _tr("모드") + Arrow(ColMode);
        }

        // ------------------------------------------------------------------ 정렬

        private GridViewColumn? _sortCol;
        private bool _sortAsc = true;

        /// <summary>머리글을 누르면 그 열로 정렬(다시 누르면 반대 방향). 재생 목록의 순서 자체가 바뀌므로 다음 곡도 바뀐 순서를 따른다.</summary>
        private void OnHeaderClick(object sender, RoutedEventArgs e)
        {
            if (e.OriginalSource is not GridViewColumnHeader { Column: { } col }) return;
            if (_sortCol == col) _sortAsc = !_sortAsc;
            else { _sortCol = col; _sortAsc = true; }
            ApplySort();
        }

        private void ApplySort()
        {
            var col = _sortCol;
            if (col == null || _items.Count < 2) { RefreshList(); return; }
            var nat = new NaturalComparer();
            Comparison<PlaylistItem> cmp;
            if (col == ColTitle) cmp = (a, b) => nat.Compare(a.Name, b.Name);
            else if (col == ColFolder) cmp = (a, b) => { int c = nat.Compare(a.Folder, b.Folder); return c != 0 ? c : nat.Compare(a.Name, b.Name); };
            else if (col == ColTime) cmp = (a, b) => a.InfoLoaded == b.InfoLoaded ? a.Duration.CompareTo(b.Duration) : (a.InfoLoaded ? -1 : 1);
            else if (col == ColMode) cmp = (a, b) => { int c = string.Compare(a.ModeText, b.ModeText, StringComparison.OrdinalIgnoreCase); return c != 0 ? c : nat.Compare(a.Name, b.Name); };
            else cmp = (a, b) => a.Order.CompareTo(b.Order);   // [#]
            int dir = _sortAsc ? 1 : -1;
            // 같은 값끼리는 목록에 더한 차례를 지킨다(안정 정렬)
            var sorted = _items.OrderBy(i => i, Comparer<PlaylistItem>.Create((a, b) =>
            {
                int c = dir * cmp(a, b);
                return c != 0 ? c : a.Order.CompareTo(b.Order);
            })).ToList();

            var currentItem = _current >= 0 && _current < _items.Count ? _items[_current] : null;
            var selected = PlayList.SelectedItems.Cast<PlaylistItem>().ToList();
            for (int i = 0; i < sorted.Count; i++)
            {
                int old = _items.IndexOf(sorted[i]);
                if (old != i) _items.Move(old, i);
            }
            _current = currentItem != null ? _items.IndexOf(currentItem) : -1;
            foreach (var s in selected) PlayList.SelectedItems.Add(s);
            RefreshList();
            if (_current >= 0) PlayList.ScrollIntoView(_items[_current]);
        }

        private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 제목 칸이 나머지 폭을 차지한다(번호 56 + 폴더 + 시간 + 모드 + 스크롤바/테두리 여유)
            double fixedW = ColNo.Width + ColFolder.Width + ColTime.Width + ColMode.Width + 22;
            ColTitle.Width = Math.Max(120, PlayList.ActualWidth - fixedW);
        }

        private int _infoGen;

        /// <summary>목록에서 아직 정보(길이, 모드)를 모르는 곡을 뒤에서 하나씩 읽어 채운다. 재생과 화면은 막지 않는다.</summary>
        private void StartInfoScan()
        {
            var todo = _items.Where(i => !i.InfoLoaded).ToList();
            if (todo.Count == 0) return;
            int gen = ++_infoGen;
            var dispatcher = Dispatcher;
            var failText = _tr("읽을 수 없음");
            System.Threading.Tasks.Task.Run(() =>
            {
                foreach (var item in todo)
                {
                    if (gen != _infoGen) return;
                    double duration = 0; string mode, time;
                    try
                    {
                        var seq = SmfSequence.Load(item.Path);
                        duration = seq.Duration; mode = KindName(seq.Kind); time = Fmt(seq.Duration);
                    }
                    catch { mode = failText; time = "-"; }
                    dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                    {
                        if (gen != _infoGen) return;
                        item.SetInfo(duration, mode, time);
                        UpdateHeaders();
                    }));
                }
                // 다 읽었을 때, 시간/모드로 정렬해 둔 상태면 이제 알게 된 값으로 다시 정렬한다
                dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
                {
                    if (gen == _infoGen && (_sortCol == ColTime || _sortCol == ColMode)) ApplySort();
                }));
            });
        }

        private void SetListVisible(bool visible)
        {
            _listVisible = visible;
            if (visible) _compact = false;   // 목록을 보려는 것이니 간략 보기는 끝낸다
            ApplyLayout();
            if (visible && _current >= 0 && _current < _items.Count) PlayList.ScrollIntoView(_items[_current]);
        }

        private bool _listVisible;
        private bool _compact;

        /// <summary>간략 보기: 건반과 목록을 접고 정보창 / 위치 / 조작 / 레벨만 남긴다(창 높이는 내용에 맞춰 줄어든다).</summary>
        private void SetCompact(bool compact)
        {
            _compact = compact;
            ApplyLayout();
            if (!compact && _listVisible && _current >= 0 && _current < _items.Count) PlayList.ScrollIntoView(_items[_current]);
        }

        private void OnCompactClick(object sender, RoutedEventArgs e) => SetCompact(!_compact);

        private void ApplyLayout()
        {
            Keys.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
            ProgRow.Visibility = _compact ? Visibility.Collapsed : Visibility.Visible;
            ListPanel.Visibility = !_compact && _listVisible ? Visibility.Visible : Visibility.Collapsed;
            BtnList.Foreground = new SolidColorBrush(!_compact && _listVisible ? Color.FromRgb(0xA8, 0xA2, 0xFF) : Color.FromRgb(0xB9, 0xB9, 0xC6));
            BtnCompact.Content = _compact ? "" : "";     // 전체 화면 / 창으로 되돌리기 모양
            BtnCompact.ToolTip = _tr(_compact ? "전체 보기" : "간략 보기");
            FitHeight();
        }

        private const double MinListHeight = 80;
        private double _listHeight = 280;

        /// <summary>
        /// 창 높이를 내용에 맞춘다. 목록을 보일 때만 세로로 늘일 수 있고(늘인 만큼이 목록 높이로 기억된다),
        /// 목록이 없거나 간략 보기일 때는 내용 높이로 고정된다(세로 가장자리 끌기도 막는다).
        /// </summary>
        private void FitHeight()
        {
            if (!IsLoaded) return;
            bool showList = !_compact && _listVisible;
            var saved = ListPanel.Visibility;
            ListPanel.Visibility = Visibility.Collapsed;
            RootGrid.Measure(new Size(RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : Width, double.PositiveInfinity));
            double baseH = RootGrid.DesiredSize.Height;
            ListPanel.Visibility = saved;
            double frame = ActualHeight - RootGrid.ActualHeight;       // 창 테두리가 더하는 높이(있다면)
            if (frame < 0 || frame > 20) frame = 0;
            double content = baseH + frame;
            MinHeight = showList ? content + 10 + MinListHeight : content;
            double target = showList ? content + 10 + _listHeight : content;
            Height = target;
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            if (chrome != null) chrome.ResizeBorderThickness = showList ? new Thickness(6) : new Thickness(6, 0, 6, 0);
        }

        private void OnListToggle(object sender, RoutedEventArgs e) => SetListVisible(!(_listVisible && !_compact));

        private void ClearList()
        {
            _player.Stop();
            _infoGen++;
            _playToken++;
            _items.Clear();
            _current = -1;
            RefreshList();
            ShowIdle();
        }

        private void OnOpenFilesClick(object sender, RoutedEventArgs e) => OpenFiles();

        private void OpenFiles()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = _tr("MIDI 파일 열기"),
                Filter = _tr("MIDI 파일") + "|*.mid;*.midi;*.kar;*.rmi|" + _tr("모든 파일") + "|*.*",
                Multiselect = true,
            };
            if (dlg.ShowDialog(this) != true) return;
            int first = AddPaths(dlg.FileNames);
            if (first >= 0) PlayIndex(first);
        }

        private void OpenFolder()
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = _tr("MIDI 파일이 있는 폴더") };
            if (dlg.ShowDialog(this) != true) return;
            int first = AddPaths(new[] { dlg.FolderName });
            if (first >= 0) PlayIndex(first);
        }

        private void OnDropFiles(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
            int first = AddPaths(paths);
            if (first >= 0) PlayIndex(first);
        }

        private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // 머리글 더블클릭은 무시하고, 곡 줄을 더블클릭했을 때만 그 곡을 재생한다.
            if (e.OriginalSource is DependencyObject src && ItemsControl.ContainerFromElement(PlayList, src) is ListViewItem row)
            {
                int index = PlayList.ItemContainerGenerator.IndexFromContainer(row);
                if (index >= 0) PlayIndex(index);
            }
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && PlayList.SelectedIndex >= 0) { PlayIndex(PlayList.SelectedIndex); e.Handled = true; }
            else if (e.Key == Key.Delete)
            {
                var sel = PlayList.SelectedItems.Cast<PlaylistItem>().ToList();
                if (sel.Count == 0) return;
                var currentItem = _current >= 0 && _current < _items.Count ? _items[_current] : null;
                foreach (var s in sel) _items.Remove(s);
                _current = currentItem != null ? _items.IndexOf(currentItem) : -1;
                if (currentItem != null && _current < 0) { _player.Stop(); ShowIdle(); }
                RefreshList();
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------------ 재생

        /// <summary>번호의 곡을 읽어서 처음부터 재생한다. 읽을 수 없는 곡은 건너뛴다(목록이 전부 못 읽는 곡이면 멈춘다).</summary>
        private void PlayIndex(int index)
        {
            for (int tries = 0; tries < _items.Count; tries++)
            {
                int i = (index + tries) % _items.Count;
                try
                {
                    var seq = SmfSequence.Load(_items[i].Path);
                    _player.Load(seq);
                    _current = i;
                    _items[i].SetInfo(seq.Duration, KindName(seq.Kind), Fmt(seq.Duration));
                    RefreshList();
                    ShowSong(seq, i);
                    PlayList.SelectedIndex = i;
                    if (_listVisible && !_compact) PlayList.ScrollIntoView(_items[i]);
                    BeginPlay();
                    return;
                }
                catch (Exception ex)
                {
                    _player.Stop();
                    _current = i;
                    RefreshList();
                    TitleText.Text = $"{i + 1}/{_items.Count}  {_items[i].Name}";
                    OutText.Text = _tr("읽을 수 없는 파일") + ": " + _tr(ex.Message);
                    OutText.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0x9A, 0x5A));
                    if (_items.Count == 1) return;
                }
            }
        }

        private void ShowIdle()
        {
            TitleText.Text = _items.Count > 0 ? _tr("재생 목록") + $" ({_items.Count})" : _tr("MIDI 파일을 열어 주세요");
            InfoText.Text = "";
            KindText.Text = "-";
            BpmText.Text = ""; SigText.Text = ""; SpeedText.Text = "";
            TimeText.Text = Fmt(0); TotalText.Text = "/ " + Fmt(0);
            BarText.Text = "  1   1   0";
            SeekBar.Value = 0;
            UpdateOutText();
        }

        private void ShowSong(SmfSequence seq, int index)
        {
            TitleText.Text = $"{index + 1}/{_items.Count}  {seq.Name}";
            InfoText.Text = $"Type: {seq.Format}   Tracks: {seq.TrackCount}   PPQN: {(seq.Ppqn > 0 ? seq.Ppqn.ToString() : "SMPTE")}";
            KindText.Text = KindName(seq.Kind);
            TotalText.Text = "/ " + Fmt(seq.Duration);
            SigText.Text = $"{seq.FirstSigNum}/{seq.FirstSigDen}";
            UpdateOutText();
        }

        private void OnPlayClick(object sender, RoutedEventArgs e)
        {
            switch (_player.State)
            {
                case PlayState.Playing: _player.Pause(); break;
                case PlayState.Paused: BeginPlay(); break;
                default:
                    if (_items.Count == 0) { OpenFiles(); return; }
                    if (_player.Sequence == null || _current < 0) PlayIndex(Math.Max(0, _current));
                    else BeginPlay();
                    break;
            }
        }

        private void OnStopClick(object sender, RoutedEventArgs e) { _playToken++; _player.Stop(); }

        private int _playToken;

        /// <summary>
        /// 재생을 시작한다. 앱 안의 소리 모듈이 아직 꺼져 있으면 켜지는 동안(몇 초) 창은 그대로 움직이게 두고,
        /// 다 켜지면 재생한다(켜지기 전에 재생하면 앞부분의 음과 설정이 사라진다). 기다리는 사이에 정지하거나 다른 곡을 고르면 이 재생은 취소된다.
        /// </summary>
        private async void BeginPlay()
        {
            int token = ++_playToken;
            var ready = _ensureStarted();
            if (!ready.IsCompleted)
            {
                OutText.Text = _tr("소리 모듈을 켜는 중...") + " (" + _tr("곧 재생됩니다") + ")";
                OutText.Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xC8, 0x6A));
                try { await ready; } catch { }
                if (token != _playToken || _forceClose) return;
                UpdateOutText();
            }
            _player.Play();
        }

        private void OnPrevClick(object sender, RoutedEventArgs e)
        {
            if (_items.Count == 0) return;
            if (_player.State != PlayState.Stopped && _player.Position > 3.0) { _player.Seek(0); return; }
            int n = _current - 1;
            if (n < 0) n = _repeat == 1 ? _items.Count - 1 : 0;
            PlayIndex(n);
        }

        private void OnNextClick(object sender, RoutedEventArgs e)
        {
            if (_items.Count == 0) return;
            int n = _current + 1;
            if (n >= _items.Count)
            {
                if (_repeat != 1) { _player.Stop(); return; }
                n = 0;
            }
            PlayIndex(n);
        }

        private void OnSongFinished()
        {
            if (_items.Count == 0) return;
            if (_repeat == 2) { _player.Play(); return; }
            int n = _current + 1;
            if (n >= _items.Count)
            {
                if (_repeat != 1) return;
                n = 0;
            }
            PlayIndex(n);
        }

        private void OnRepeatClick(object sender, RoutedEventArgs e)
        {
            _repeat = (_repeat + 1) % 3;
            UpdateRepeatButton();
        }

        private void UpdateRepeatButton()
        {
            BtnRepeat.Content = _repeat == 2 ? "" : "";
            BtnRepeat.Foreground = new SolidColorBrush(_repeat == 0 ? Color.FromRgb(0xE8, 0xE8, 0xED) : Color.FromRgb(0xA8, 0xA2, 0xFF));
            BtnRepeat.ToolTip = _repeat switch { 1 => _tr("반복: 전체"), 2 => _tr("반복: 한 곡"), _ => _tr("반복: 없음") };
        }

        private void OnTempoChanged(double v)
        {
            _player.Speed = v / 100.0;
            TempoLabel.Text = _tr("템포") + $" {v:0}%";
        }

        private void OnVolumeChanged(double v)
        {
            _player.Master = v / 100.0;
            VolumeLabel.Text = _tr("음량") + $" {v:0}%";
        }

        private void OnRecordClick(object sender, RoutedEventArgs e) => _recordToggle();

        // ------------------------------------------------------------------ 화면 갱신

        private static string Fmt(double t)
        {
            if (t < 0) t = 0;
            int cs = (int)(t * 100) % 100, s = (int)t;
            return $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}.{cs:00}";
        }

        private void OnTick()
        {
            var seq = _player.Sequence;
            var state = _player.State;
            bool playing = state == PlayState.Playing;
            if (playing != _shownPlaying) { _shownPlaying = playing; BtnPlay.Content = playing ? "" : ""; }
            bool recording = _isRecording();
            if (recording != _shownRecording) { _shownRecording = recording; BtnRecord.Foreground = recording ? RecOnBrush : RecOffBrush; }

            if (seq != null)
            {
                double dur = seq.Duration;
                double pos = SeekBar.IsDragging ? SeekBar.Value * dur : _player.Position;
                if (!SeekBar.IsDragging) SeekBar.Value = dur > 0 ? pos / dur : 0;
                TimeText.Text = Fmt(pos);
                var (bar, beat, tick) = seq.BarBeatAt(pos);
                BarText.Text = $"{bar,3} {beat,3} {tick,3}";
                double bpm = seq.BpmAt(pos) * _player.Speed;
                BpmText.Text = bpm > 0 ? $"{bpm:0.00} BPM" : "";
                SpeedText.Text = Math.Abs(_player.Speed - 1.0) > 0.005 ? $"x{_player.Speed:0.00}" : "";
            }

            // 레벨은 점점 줄어든다(노트 온 때 재생 스레드가 올린다).
            var lv = _player.ChannelLevel;
            bool anyLevel = false;
            for (int c = 0; c < 16; c++)
            {
                lv[c] = lv[c] > 0.02f ? lv[c] * 0.86f : 0f;
                if (lv[c] > 0f) anyLevel = true;
            }
            if (anyLevel || _drewLevels) Meters.InvalidateVisual();   // 다 꺼진 뒤 한 번 더 그려서 빈 막대로 만든다
            _drewLevels = anyLevel;
            if (!_compact)
            {
                if (playing || _drewKeys) Keys.InvalidateVisual();    // 멈춘 뒤에도 한 번 더(남은 눌린 건반을 지운다)
                _drewKeys = playing;
                UpdateProgramText();
            }
        }

        private static readonly Brush RecOnBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x3B)));
        private static readonly Brush RecOffBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xA0, 0x50, 0x50)));
        private static Brush Frozen(Brush b) { b.Freeze(); return b; }
        private bool? _shownPlaying, _shownRecording;
        private bool _drewLevels, _drewKeys;

        // ------------------------------------------------------------------ 채널 / 음색

        private int _progChannel;   // 0~15

        private void UpdateProgramText()
        {
            int program = _player.Program[_progChannel];
            if (_progShownChannel == _progChannel && _progShownProgram == program) return;
            _progShownChannel = _progChannel; _progShownProgram = program;
            ProgText.Text = GmNames.Label(_progChannel, program);
        }

        private int _progShownChannel = -1, _progShownProgram = -1;

        private void SetProgChannel(int ch)
        {
            _progChannel = (ch % 16 + 16) % 16;
            ChText.Text = (_progChannel + 1).ToString();
            UpdateProgramText();
        }

        private void OnChPrev(object sender, RoutedEventArgs e) => SetProgChannel(_progChannel - 1);
        private void OnChNext(object sender, RoutedEventArgs e) => SetProgChannel(_progChannel + 1);

        private void OnProgramClick(object sender, RoutedEventArgs e)
        {
            int ch = _progChannel, current = _player.Program[ch];
            var items = new List<(string? text, bool check, Action? act)>();
            if (ch == 9)
                foreach (int kit in new[] { 0, 1, 8, 16, 24, 25, 26, 32, 40, 48, 56, 127 })
                    items.Add((GmNames.Label(ch, kit), kit == current, () => ChooseProgram(ch, kit)));
            else
                for (int p = 0; p < 128; p++)
                {
                    int program = p;
                    items.Add((GmNames.Label(ch, p), p == current, () => ChooseProgram(ch, program)));
                }
            ShowMenu((FrameworkElement)sender, items, scrollHeight: 340, placement: PlacementMode.Top);
        }

        private async void ChooseProgram(int ch, int program)
        {
            try { await _ensureStarted(); } catch { }
            if (_forceClose) return;
            _player.SendProgram(ch, program);
            UpdateProgramText();
        }

        // 파일 이름의 숫자를 숫자로 비교한다(02829 < 10000, "곡 2" < "곡 10").
        private sealed class NaturalComparer : IComparer<string>
        {
            public int Compare(string? a, string? b)
            {
                a ??= ""; b ??= "";
                int i = 0, j = 0;
                while (i < a.Length && j < b.Length)
                {
                    if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
                    {
                        int si = i, sj = j;
                        while (i < a.Length && char.IsDigit(a[i])) i++;
                        while (j < b.Length && char.IsDigit(b[j])) j++;
                        var na = a.Substring(si, i - si).TrimStart('0'); var nb = b.Substring(sj, j - sj).TrimStart('0');
                        int c = na.Length != nb.Length ? na.Length.CompareTo(nb.Length) : string.CompareOrdinal(na, nb);
                        if (c != 0) return c;
                    }
                    else
                    {
                        int c = char.ToUpperInvariant(a[i]).CompareTo(char.ToUpperInvariant(b[j]));
                        if (c != 0) return c;
                        i++; j++;
                    }
                }
                return (a.Length - i).CompareTo(b.Length - j);
            }
        }
    }
}
