using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SPWare.VirtualSoundCanvas.Player
{
    /// <summary>채널(0-15)별 표시 색. 10번 채널(드럼)은 주황.</summary>
    internal static class ChannelColors
    {
        public static readonly Color[] Colors = Build();

        private static Color[] Build()
        {
            var c = new Color[16];
            for (int i = 0; i < 16; i++)
            {
                c[i] = i == 9 ? Color.FromRgb(0xFF, 0xAA, 0x3C) : FromHsv(i * 360.0 / 16, 0.62, 0.98);
            }
            return c;
        }

        private static Color FromHsv(double h, double s, double v)
        {
            double c = v * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = v - c;
            double r, g, b;
            if (h < 60) (r, g, b) = (c, x, 0);
            else if (h < 120) (r, g, b) = (x, c, 0);
            else if (h < 180) (r, g, b) = (0, c, x);
            else if (h < 240) (r, g, b) = (0, x, c);
            else if (h < 300) (r, g, b) = (x, 0, c);
            else (r, g, b) = (c, 0, x);
            return Color.FromRgb((byte)((r + m) * 255), (byte)((g + m) * 255), (byte)((b + m) * 255));
        }
    }

    /// <summary>다크 슬라이더(위치/템포/음량 공용). 끄는 동안은 Dragging, 놓거나 눌렀을 때는 Committed가 발생한다.</summary>
    public sealed class DarkSlider : FrameworkElement
    {
        private static readonly Brush TrackBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x3A, 0x3A, 0x48)));
        private static readonly Brush FillBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x78, 0x70, 0xE8)));
        private static readonly Brush ThumbBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE8, 0xE8, 0xED)));
        private static readonly Brush ThumbActive = Freeze(new SolidColorBrush(Color.FromRgb(0xA8, 0xA2, 0xFF)));
        private static readonly Brush Hit = Freeze(new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        private double _min, _max = 1, _value;
        private bool _dragging;

        public double Minimum { get => _min; set { _min = value; InvalidateVisual(); } }
        public double Maximum { get => _max; set { _max = value; InvalidateVisual(); } }
        /// <summary>더블클릭하면 돌아갈 값(NaN이면 없음).</summary>
        public double DefaultValue { get; set; } = double.NaN;
        public bool IsDragging => _dragging;

        public double Value
        {
            get => _value;
            set
            {
                value = Math.Clamp(value, _min, _max);
                if (value == _value) return;
                _value = value;
                InvalidateVisual();
            }
        }

        public event Action<double>? Dragging;
        public event Action<double>? Committed;

        public DarkSlider()
        {
            Height = 20;
            Cursor = Cursors.Hand;
            SnapsToDevicePixels = true;
        }

        private double FromX(double x)
        {
            double w = Math.Max(1, ActualWidth - 12);
            double t = Math.Clamp((x - 6) / w, 0, 1);
            return _min + t * (_max - _min);
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight, cy = h / 2;
            dc.DrawRectangle(Hit, null, new Rect(0, 0, w, h));
            double range = _max - _min;
            double t = range > 0 ? (_value - _min) / range : 0;
            double x = 6 + t * Math.Max(0, w - 12);
            dc.DrawRoundedRectangle(TrackBrush, null, new Rect(6, cy - 2, Math.Max(0, w - 12), 4), 2, 2);
            if (x > 6) dc.DrawRoundedRectangle(FillBrush, null, new Rect(6, cy - 2, x - 6, 4), 2, 2);
            dc.DrawEllipse(_dragging ? ThumbActive : ThumbBrush, null, new Point(x, cy), 6, 6);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            if (e.ClickCount == 2 && !double.IsNaN(DefaultValue))
            {
                Value = DefaultValue;
                Committed?.Invoke(_value);
                e.Handled = true;
                return;
            }
            _dragging = true;
            CaptureMouse();
            Value = FromX(e.GetPosition(this).X);
            Dragging?.Invoke(_value);
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_dragging) return;
            Value = FromX(e.GetPosition(this).X);
            Dragging?.Invoke(_value);
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            if (!_dragging) return;
            _dragging = false;
            ReleaseMouseCapture();
            Value = FromX(e.GetPosition(this).X);
            InvalidateVisual();
            Committed?.Invoke(_value);
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            if (_dragging) { _dragging = false; InvalidateVisual(); Committed?.Invoke(_value); }
        }
    }

    /// <summary>88건반(A0-C8). 소리 나는 건반을 채널 색으로 칠한다.</summary>
    public sealed class PianoKeyboard : FrameworkElement
    {
        private const int Low = 21, High = 108;
        private static readonly bool[] IsBlack = { false, true, false, true, false, false, true, false, true, false, true, false };
        private static readonly Brush WhiteKey = Freeze(new SolidColorBrush(Color.FromRgb(0xF2, 0xF2, 0xF4)));
        private static readonly Brush BlackKey = Freeze(new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x18)));
        private static readonly Pen KeyEdge = FreezePen(new Pen(new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x3A)), 1));
        private static readonly Brush[] Lit = Array.ConvertAll(ChannelColors.Colors, c => Freeze(new SolidColorBrush(c)));

        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
        private static Pen FreezePen(Pen p) { p.Brush.Freeze(); p.Freeze(); return p; }

        /// <summary>재생기의 Held[채널, 노트] 배열(읽기만 한다).</summary>
        public int[,]? Held { get; set; }

        public PianoKeyboard() { Height = 58; SnapsToDevicePixels = true; ClipToBounds = true; }

        private int LitChannel(int note)
        {
            var h = Held;
            if (h == null) return -1;
            for (int c = 0; c < 16; c++) if (h[c, note] > 0) return c;
            return -1;
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            int whites = 0;
            for (int n = Low; n <= High; n++) if (!IsBlack[n % 12]) whites++;
            double kw = w / whites;

            // 흰 건반
            int wi = 0;
            for (int n = Low; n <= High; n++)
            {
                if (IsBlack[n % 12]) continue;
                int ch = LitChannel(n);
                dc.DrawRectangle(ch >= 0 ? Lit[ch] : WhiteKey, KeyEdge, new Rect(wi * kw, 0, kw, h));
                wi++;
            }
            // 검은 건반(앞선 흰 건반의 오른쪽 가장자리에 걸친다)
            wi = 0;
            double bw = kw * 0.62, bh = h * 0.62;
            for (int n = Low; n <= High; n++)
            {
                if (!IsBlack[n % 12]) { wi++; continue; }
                int ch = LitChannel(n);
                dc.DrawRectangle(ch >= 0 ? Lit[ch] : BlackKey, KeyEdge, new Rect(wi * kw - bw / 2, 0, bw, bh));
            }
        }
    }

    /// <summary>채널 16개의 레벨 막대(노트 온 세기, 점점 줄어든다).</summary>
    public sealed class ChannelMeters : FrameworkElement
    {
        private static readonly Brush Back = Freeze(new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x26)));
        private static readonly Brush Label = Freeze(new SolidColorBrush(Color.FromRgb(0x7A, 0x7A, 0x88)));
        private static readonly Brush[] Bars = Array.ConvertAll(ChannelColors.Colors, c => Freeze(new SolidColorBrush(c)));
        private static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }

        public float[]? Levels { get; set; }

        public ChannelMeters() { SnapsToDevicePixels = true; ClipToBounds = true; }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            dc.DrawRoundedRectangle(Back, null, new Rect(0, 0, w, h), 4, 4);
            const int segs = 14;
            double colW = (w - 8) / 16.0, top = 6, bottom = h - 6;
            double segH = (bottom - top) / segs;
            var lv = Levels;
            for (int c = 0; c < 16; c++)
            {
                double x = 4 + c * colW + 1;
                int lit = lv == null ? 0 : (int)Math.Ceiling(Math.Clamp(lv[c], 0, 1) * segs);
                for (int s = 0; s < segs; s++)
                {
                    double y = bottom - (s + 1) * segH + 1;
                    bool on = s < lit;
                    var brush = Bars[c];
                    dc.PushOpacity(on ? 1.0 : 0.13);
                    dc.DrawRectangle(brush, null, new Rect(x, y, Math.Max(1, colW - 2), Math.Max(1, segH - 2)));
                    dc.Pop();
                }
            }
        }
    }
}
