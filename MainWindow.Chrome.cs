using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace SPWare.VirtualSoundCanvas
{
    /// <summary>
    /// 직접 그린 다크 타이틀바(모듈 / 크기 메뉴 + 최소화 / 닫기)와 화면 배율.
    /// 배율은 창 폭에서 정해진다: 폭 = BaseWidth x 배율. 그래서 메뉴로 고르든 가장자리를 끌든 같은 방식으로 앞판, 글자, 버튼이
    /// 함께 커지고 작아진다. 100%(= BaseWidth)는 예전 기본 창의 안쪽 폭과 같다.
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
            ModulePopup.Closed += (_, _) => _menuClosedAt = DateTime.UtcNow;
            SizePopup.Closed += (_, _) => _menuClosedAt = DateTime.UtcNow;
        }

        /// <summary>창이 내용에 맞춰 늘어나는 최대 높이. 내용이 배율만큼 커지므로 같이 키우고, 작업 영역을 넘지 않는다.</summary>
        private double ComputeMaxHeight(Rect workArea) =>
            Math.Min(workArea.Height, MaxWindowHeight * _uiScale + TitleBarHeight);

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
        // 타이틀바 단추와 메뉴
        // ---------------------------------------------------------------

        private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

        /// <summary>메뉴가 열려 있을 때 같은 단추를 누르면 (바깥 클릭으로) 닫힌 직후에 다시 열리는 것을 막는다.</summary>
        private bool JustClosedMenu() => (DateTime.UtcNow - _menuClosedAt).TotalMilliseconds < 250;

        private void OnModuleMenuClick(object sender, RoutedEventArgs e)
        {
            if (JustClosedMenu()) return;
            ModuleItems.Children.Clear();
            // 화면에서는 숨겼지만 기기 탭(RadioButton)이 "지금 어느 장치를 보여 줄지"의 기준이다. 메뉴는 그 목록을 그대로 쓴다.
            foreach (var tab in EngineTabGrid.Children.OfType<RadioButton>())
            {
                var t = tab;
                ModuleItems.Children.Add(MakeMenuItem(t.Content?.ToString() ?? "", t.IsChecked == true, () => t.IsChecked = true, ModulePopup));
            }
            ModulePopup.IsOpen = true;
        }

        private void OnSizeMenuClick(object sender, RoutedEventArgs e)
        {
            if (JustClosedMenu()) return;
            SizeItems.Children.Clear();
            foreach (var p in ScalePresets)
            {
                double preset = p;
                bool current = Math.Abs(_uiScale - preset) < 0.01;
                SizeItems.Children.Add(MakeMenuItem($"{preset * 100:0}%", current, () => SetScalePreset(preset), SizePopup));
            }
            SizePopup.IsOpen = true;
        }

        private Button MakeMenuItem(string text, bool isChecked, Action onClick, System.Windows.Controls.Primitives.Popup popup)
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
                popup.IsOpen = false;
                onClick();
            };
            return button;
        }

        private Size _sizeMoveStart;

        /// <summary>
        /// 제목 줄을 두 번 눌러 최대화되는 것을 막는다(폭이 곧 배율이라 최대화하면 화면이 너무 커진다).
        /// 또 창 가장자리를 끌어 폭만 바꾼 경우(높이는 그대로)에는, 끌기가 끝난 뒤 새 배율에 맞는 높이로 한 번 맞춘다.
        /// 높이를 직접 끈 경우는 그 높이를 존중한다.
        /// </summary>
        private IntPtr ChromeWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            const int WM_NCLBUTTONDBLCLK = 0x00A3;
            const int WM_ENTERSIZEMOVE = 0x0231;
            const int WM_EXITSIZEMOVE = 0x0232;
            const int HTCAPTION = 2;
            if (msg == WM_NCLBUTTONDBLCLK && wParam.ToInt64() == HTCAPTION)
            {
                handled = true;
            }
            else if (msg == WM_ENTERSIZEMOVE)
            {
                _sizeMoveStart = new Size(ActualWidth, ActualHeight);
            }
            else if (msg == WM_EXITSIZEMOVE)
            {
                bool widthChanged = Math.Abs(ActualWidth - _sizeMoveStart.Width) > 0.5;
                bool heightChanged = Math.Abs(ActualHeight - _sizeMoveStart.Height) > 0.5;
                if (widthChanged && !heightChanged) FitWindowToContent(force: true);
            }
            return IntPtr.Zero;
        }
    }
}
