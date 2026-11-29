using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;

namespace SPWare.VirtualSoundCanvas
{
    /// <summary>
    /// 직접 그린 다크 타이틀바(아이콘 메뉴 = 모듈 / 크기 / 종료, 최소화, 닫기), 화면 배율, 트레이, 설정/도움말 창.
    /// 배율은 창 폭에서 정해진다: 폭 = BaseWidth x 배율. 그래서 메뉴로 고르든 가장자리를 끌든 같은 방식으로 앞판, 글자, 버튼이
    /// 함께 커지고 작아진다. 100%(= BaseWidth)는 예전 기본 창의 안쪽 폭과 같다.
    /// 창 높이는 언제나 내용(앞판 + 버튼 줄)에 맞춘다: 끄는 동안에도 폭에서 정한 배율대로 높이를 계산해 비율을 지킨다.
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>배율 100%일 때의 창 폭(DIP). 예전 창은 폭 750에서 창틀 16을 뺀 734가 안쪽 폭이었다.</summary>
        private const double BaseWidth = 734;
        private const double MinScale = 0.5;
        private const double MaxScale = 3.0;
        private const double TitleBarHeight = 35;   // 타이틀바 34 + 아래 줄 1
        private static readonly double[] ScalePresets = { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };

        private double _uiScale = 1.0;
        private DateTime _menuClosedAt = DateTime.MinValue;
        private bool _exiting;

        /// <summary>공개판이 영어 번역을 끼워 넣는 자리(다른 빌드는 그대로 둔다).</summary>
        partial void TranslateHook(ref string text);
        /// <summary>설정/도움말 창이 열릴 때(템플릿이 만든 요소까지 번역하려고) 공개판이 쓰는 자리.</summary>
        partial void AuxWindowLoaded(Window window);

        private string Tr(string korean)
        {
            TranslateHook(ref korean);
            return korean;
        }

        /// <summary>생성자에서 창 크기를 되살린 뒤에 부른다.</summary>
        private void InitChrome()
        {
            MaxWidth = Math.Min(SystemParameters.WorkArea.Width, BaseWidth * MaxScale);
            ApplyScale(Width / BaseWidth);
            SizeChanged += OnChromeSizeChanged;
            SourceInitialized += (_, _) =>
            {
                if (PresentationSource.FromVisual(this) is HwndSource src) src.AddHook(ChromeWndProc);
            };
            IconPopup.Closed += (_, _) =>
            {
                SubPopup.IsOpen = false;
                _menuClosedAt = DateTime.UtcNow;
            };
            if (Application.Current != null) Application.Current.SessionEnding += (_, _) => _exiting = true;   // 로그오프/시스템 종료는 트레이로 안 보낸다

            // 설정과 도움말 본문은 XAML에서는 이 창 안에 있지만, 떼어 내서 따로 창에 넣는다(컨트롤 이름과 이벤트 연결은 그대로).
            // 창은 처음 열 때 만든다(소유자 창이 한 번 보인 뒤라야 Owner를 걸 수 있다).
            DetachFromParent(SecAll);
            DetachFromParent(SecHelp);
            SecAll.IsExpanded = true;
            SecHelp.IsExpanded = true;
        }

        /// <summary>창이 내용에 맞춰 늘어나는 최대 높이. 내용이 배율만큼 커지므로 같이 키우고, 작업 영역을 넘지 않는다.</summary>
        private double ComputeMaxHeight(Rect workArea) =>
            Math.Min(workArea.Height, MaxWindowHeight * _uiScale + TitleBarHeight);

        /// <summary>배율 s에서 내용에 딱 맞는 창 높이(DIP). 내용의 배치 폭은 배율과 무관하게 일정하므로(폭/배율 = 734) 높이도 일정하다.</summary>
        private double ContentHeightAt(double scale) =>
            (ContentRoot.ActualHeight + ContentScroll.Padding.Top + ContentScroll.Padding.Bottom) * scale + TitleBarHeight;

        private void ApplyScale(double scale)
        {
            _uiScale = Math.Clamp(scale, MinScale, MaxScale);
            UiScale.ScaleX = _uiScale;
            UiScale.ScaleY = _uiScale;
            MaxHeight = ComputeMaxHeight(SystemParameters.WorkArea);
        }

        private void OnChromeSizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (!e.WidthChanged) return;
            ApplyScale(e.NewSize.Width / BaseWidth);   // 끄는 동안에도 앞판이 같이 커지고 작아진다
        }

        private void SetScalePreset(double preset)
        {
            var work = SystemParameters.WorkArea;
            if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
            double w = Math.Min(BaseWidth * preset, work.Width);
            ApplyScale(w / BaseWidth);   // 먼저 배율을 바꿔 두어야 아래의 높이 맞춤이 새 크기로 잰다
            Width = w;
            if (Left + w > work.Right) Left = work.Right - w;
            if (Left < work.Left) Left = work.Left;
            FitWindowToContent(force: true);
        }

        // ---------------------------------------------------------------
        // 타이틀바 아이콘 메뉴 (모듈 / 크기 / 종료)
        // ---------------------------------------------------------------

        private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void OnCloseClick(object sender, RoutedEventArgs e) => Close();   // OnClosing이 종료 대신 트레이로 보낸다

        /// <summary>메뉴가 열려 있을 때 같은 단추를 누르면 (바깥 클릭으로) 닫힌 직후에 다시 열리는 것을 막는다.</summary>
        private bool JustClosedMenu() => (DateTime.UtcNow - _menuClosedAt).TotalMilliseconds < 250;

        private void OnIconMenuClick(object sender, RoutedEventArgs e)
        {
            if (JustClosedMenu()) return;
            SubPopup.IsOpen = false;
            IconPopup.IsOpen = true;
        }

        /// <summary>[모듈] / [크기] 줄에 마우스를 올리거나 누르면 오른쪽에 하위 메뉴를 연다.</summary>
        private void OnMenuHeaderEnter(object sender, RoutedEventArgs e)
        {
            var header = (Button)sender;
            if (SubPopup.IsOpen && ReferenceEquals(SubPopup.PlacementTarget, header)) return;

            SubPopup.IsOpen = false;
            SubItems.Children.Clear();
            if (ReferenceEquals(header, ModuleHeader))
            {
                // 화면에서는 숨겼지만 기기 탭(RadioButton)이 "지금 어느 장치를 보여 줄지"의 기준이다. 메뉴는 그 목록을 그대로 쓴다.
                foreach (var tab in EngineTabGrid.Children.OfType<RadioButton>())
                {
                    var t = tab;
                    SubItems.Children.Add(MakeMenuItem(t.Content?.ToString() ?? "", t.IsChecked == true, () => t.IsChecked = true));
                }
            }
            else
            {
                foreach (var p in ScalePresets)
                {
                    double preset = p;
                    bool current = Math.Abs(_uiScale - preset) < 0.01;
                    SubItems.Children.Add(MakeMenuItem($"{preset * 100:0}%", current, () => SetScalePreset(preset)));
                }
            }
            SubPopup.PlacementTarget = header;
            SubPopup.IsOpen = true;
        }

        /// <summary>하위 메뉴가 없는 줄([종료])에 올리면 열려 있던 하위 메뉴를 닫는다.</summary>
        private void OnMenuLeafEnter(object sender, RoutedEventArgs e) => SubPopup.IsOpen = false;

        private Button MakeMenuItem(string text, bool isChecked, Action onClick)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var mark = new TextBlock
            {
                Text = isChecked ? "✓" : "",
                Foreground = (Brush)FindResource("AccentLight"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            var label = new TextBlock
            {
                Text = text,
                Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xED)),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(label, 1);
            grid.Children.Add(mark);
            grid.Children.Add(label);
            var button = new Button { Style = (Style)FindResource("MenuItemButton"), Content = grid };
            button.Click += (_, _) =>
            {
                SubPopup.IsOpen = false;
                IconPopup.IsOpen = false;
                onClick();
            };
            return button;
        }

        private void OnExitClick(object sender, RoutedEventArgs e)
        {
            IconPopup.IsOpen = false;
            ExitApp();
        }

        // ---------------------------------------------------------------
        // 트레이: 닫기(X)는 종료가 아니라 트레이로 숨긴다
        // ---------------------------------------------------------------

        private TrayIcon? _tray;
        private bool _settingsWasOpen, _helpWasOpen;

        /// <summary>창을 숨기고 알림 영역 아이콘을 띄운다. 소리와 MIDI는 계속 돈다.</summary>
        private void HideToTray()
        {
            _settingsWasOpen = _settingsWin?.IsVisible == true;
            _helpWasOpen = _helpWin?.IsVisible == true;
            _settingsWin?.Hide();
            _helpWin?.Hide();
            _playerWasOpen = _playerWin?.IsVisible == true;
            _playerWin?.Hide();   // 재생은 계속된다(트레이 아이콘이나 다시 실행하면 창이 다시 열린다)
            if (_tray == null)
            {
                _tray = new TrayIcon(Title, Tr("열기"), Tr("종료"));
                _tray.Activate += RestoreFromTray;
                _tray.ExitRequested += ExitApp;
            }
            _tray.Show();
            Hide();
        }

        /// <summary>트레이에서 창을 다시 연다(트레이 아이콘, 두 번째 실행에서도 부른다).</summary>
        internal void RestoreFromTray()
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            _tray?.Hide();
            Activate();
            Topmost = true;    // Activate만으로는 다른 창 뒤에 남는 경우가 있어 잠깐 맨 위로 올렸다 내린다
            Topmost = false;
            if (_settingsWasOpen) ShowAux(settings: true);
            if (_helpWasOpen) ShowAux(settings: false);
            if (_playerWasOpen) ShowPlayer();
            _playerWasOpen = false;
            _settingsWasOpen = _helpWasOpen = false;
        }

        /// <summary>진짜 종료(트레이 메뉴 / 아이콘 메뉴의 [종료]).</summary>
        internal void ExitApp()
        {
            _exiting = true;
            _tray?.Dispose();
            _tray = null;
            Close();
        }

        // ---------------------------------------------------------------
        // 설정 / 도움말 창
        // ---------------------------------------------------------------

        private Window? _settingsWin, _helpWin;

        private static void DetachFromParent(FrameworkElement element)
        {
            if (element.Parent is Panel panel) panel.Children.Remove(element);
            else if (element.Parent is ContentControl holder) holder.Content = null;
        }

        private void OnSettingsClick(object sender, RoutedEventArgs e) => ToggleAux(settings: true);

        private void OnHelpClick(object sender, RoutedEventArgs e) => ToggleAux(settings: false);

        private void ToggleAux(bool settings)
        {
            var win = settings ? _settingsWin : _helpWin;
            if (win != null && win.IsVisible) win.Hide();
            else ShowAux(settings);
        }

        private void ShowAux(bool settings)
        {
            ref Window? slot = ref (settings ? ref _settingsWin : ref _helpWin);
            bool first = slot == null;
            slot ??= CreateAuxWindow(settings);
            var win = slot;
            if (first)
            {
                PlaceAux(win);
                // 다른 보조 창이 이미 떠 있으면 똑같은 자리에 겹치지 않게 조금 비켜 놓는다
                var other = settings ? _helpWin : _settingsWin;
                if (other != null && other.IsVisible)
                {
                    var work = SystemParameters.WorkArea;
                    win.Left = Math.Max(work.Left, Math.Min(other.Left + 28, work.Right - win.Width));
                    win.Top = Math.Max(work.Top, Math.Min(other.Top + 28, work.Bottom - win.Height));
                }
            }
            win.Show();
            if (win.WindowState == WindowState.Minimized) win.WindowState = WindowState.Normal;
            win.Activate();
        }

        private Window CreateAuxWindow(bool settings)
        {
            var work = SystemParameters.WorkArea;
            double width = settings ? 580 : 560, height = settings ? 780 : 700;
            var win = new Window
            {
                Title = Tr(settings ? "설정" : "도움말") + " - SPWare Wind Sound",
                Owner = this,
                ShowInTaskbar = false,
                Width = Math.Min(width, work.Width),
                Height = Math.Min(height, work.Height - 40),
                MinWidth = 380,
                MinHeight = 240,
                Background = Background,
                Foreground = Foreground,
                FontFamily = FontFamily,
                Icon = Icon,
                WindowStartupLocation = WindowStartupLocation.Manual,
                Content = new ScrollViewer
                {
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Padding = new Thickness(18, 18, 12, 18),
                    Content = settings ? SecAll : SecHelp,
                },
            };
            win.Resources.MergedDictionaries.Add(Resources);   // 메인 창에 정의한 스타일(카드, 섹션, 버튼 등)을 그대로 쓴다
            MakeTitleBarDark(win);
            var toggle = settings ? BtnSettings : BtnHelp;
            win.IsVisibleChanged += (_, _) => toggle.IsChecked = win.IsVisible;
            win.Loaded += (_, _) => AuxWindowLoaded(win);
            // X를 눌러도 없애지 않고 숨긴다(안의 컨트롤과 값이 그대로 유지된다). 진짜 종료일 때만 닫는다.
            win.Closing += (_, e) =>
            {
                if (_exiting) return;
                e.Cancel = true;
                win.Hide();
            };
            return win;
        }

        /// <summary>처음 열 때 메인 창 오른쪽(없으면 왼쪽, 그것도 안 되면 가운데)에 놓는다.</summary>
        private void PlaceAux(Window win)
        {
            var work = SystemParameters.WorkArea;
            double left = Left + ActualWidth + 8;
            if (left + win.Width > work.Right) left = Left - win.Width - 8;
            if (left < work.Left) left = Math.Max(work.Left, Left + (ActualWidth - win.Width) / 2);
            double top = Math.Max(work.Top, Math.Min(Top, work.Bottom - win.Height));
            win.Left = left;
            win.Top = top;
        }

        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>기본 타이틀바를 다크로(윈도 10 1903 이상 / 윈도 11). 지원하지 않는 윈도에서는 아무 일도 하지 않는다.</summary>
        private static void MakeTitleBarDark(Window window)
        {
            window.SourceInitialized += (_, _) =>
            {
                try
                {
                    IntPtr hwnd = new WindowInteropHelper(window).Handle;
                    int on = 1;
                    DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int));        // DWMWA_USE_IMMERSIVE_DARK_MODE
                    int caption = 0x00141010;                                      // DWMWA_CAPTION_COLOR (#101014, 윈도 11)
                    DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
                    int text = 0x00D6CFCF;                                         // DWMWA_TEXT_COLOR (#CFCFD6)
                    DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
                }
                catch { /* 색 지정은 꾸밈일 뿐 */ }
            };
        }

        // ---------------------------------------------------------------
        // 창 메시지: 비율 유지 크기 조절, 제목줄 더블클릭 최대화 막기
        // ---------------------------------------------------------------

        private const int WM_NCLBUTTONDBLCLK = 0x00A3;
        private const int WM_SIZING = 0x0214;
        private const int WM_ENTERSIZEMOVE = 0x0231;
        private const int WM_EXITSIZEMOVE = 0x0232;
        private const int HTCAPTION = 2;
        private const int WMSZ_LEFT = 1, WMSZ_RIGHT = 2, WMSZ_TOP = 3, WMSZ_TOPLEFT = 4, WMSZ_TOPRIGHT = 5, WMSZ_BOTTOM = 6, WMSZ_BOTTOMLEFT = 7, WMSZ_BOTTOMRIGHT = 8;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private Size _sizeMoveStart;

        /// <summary>
        /// - 제목 줄을 두 번 눌러 최대화되는 것을 막는다(폭이 곧 배율이라 최대화하면 화면이 너무 커진다).
        /// - 가장자리를 끌 때(WM_SIZING): 폭에서 배율을 정하고, 높이는 그 배율의 내용 높이로 맞춘다. 그래서 어느 장치(CM-32L, SC-88Pro 등)에서
        ///   어떤 크기로 끌어도 아래쪽이 비거나 잘리지 않는다. 위/아래 가장자리만 끌면 크기는 그대로다. 배율은 50% 아래로 내려가지 않는다.
        /// - 끌기가 끝나면(WM_EXITSIZEMOVE) 내용에 맞춘 높이로 한 번 더 맞춘다.
        /// </summary>
        private IntPtr ChromeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_NCLBUTTONDBLCLK && wParam.ToInt64() == HTCAPTION)
            {
                handled = true;
            }
            else if (msg == WM_ENTERSIZEMOVE)
            {
                _sizeMoveStart = new Size(ActualWidth, ActualHeight);
            }
            else if (msg == WM_SIZING)
            {
                handled = LockAspect(wParam.ToInt32(), lParam);
                return handled ? new IntPtr(1) : IntPtr.Zero;
            }
            else if (msg == WM_EXITSIZEMOVE)
            {
                bool changed = Math.Abs(ActualWidth - _sizeMoveStart.Width) > 0.5 || Math.Abs(ActualHeight - _sizeMoveStart.Height) > 0.5;
                if (changed) FitWindowToContent(force: true);
            }
            return IntPtr.Zero;
        }

        private bool LockAspect(int edge, IntPtr rectPtr)
        {
            if (ContentRoot.ActualHeight <= 0) return false;
            var dpi = VisualTreeHelper.GetDpi(this);
            double kx = dpi.DpiScaleX, ky = dpi.DpiScaleY;
            var r = Marshal.PtrToStructure<RECT>(rectPtr);

            bool top = edge == WMSZ_TOP || edge == WMSZ_TOPLEFT || edge == WMSZ_TOPRIGHT;
            bool left = edge == WMSZ_LEFT || edge == WMSZ_TOPLEFT || edge == WMSZ_BOTTOMLEFT;
            bool verticalOnly = edge == WMSZ_TOP || edge == WMSZ_BOTTOM;

            double wDip, hDip;
            if (verticalOnly)
            {
                wDip = ActualWidth;      // 위/아래만 끄는 것은 무시: 지금 크기 그대로
                hDip = ActualHeight;
            }
            else
            {
                wDip = Math.Clamp((r.Right - r.Left) / kx, BaseWidth * MinScale, MaxWidth);
                double scale = wDip / BaseWidth;
                hDip = Math.Min(ContentHeightAt(scale), MaxHeight);
            }

            int w = (int)Math.Round(wDip * kx), h = (int)Math.Round(hDip * ky);
            if (left) r.Left = r.Right - w; else r.Right = r.Left + w;
            if (top) r.Top = r.Bottom - h; else r.Bottom = r.Top + h;
            Marshal.StructureToPtr(r, rectPtr, false);
            return true;
        }
    }
}
