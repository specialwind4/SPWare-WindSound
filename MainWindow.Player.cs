using System;
using System.Linq;
using System.Windows;
using SPWare.VirtualSoundCanvas.Midi;
using SPWare.VirtualSoundCanvas.Player;

namespace SPWare.VirtualSoundCanvas
{
    /// <summary>MIDI 플레이어 창을 메인 창에 붙이는 부분. 플레이어의 소리는 가상 MIDI 입력과 같은 길(녹음기 -> 라우터)로 들어간다.</summary>
    public partial class MainWindow
    {
        private PlayerWindow? _playerWin;
        private bool _playerWasOpen;
        private readonly object _feedLock = new();

        /// <summary>
        /// 들어온 MIDI를 녹음기와 라우터에 넣는다. 가상 입력 스레드와 플레이어 스레드가 동시에 부를 수 있어서 한 번에 하나씩만 들어가게 한다
        /// (라우터는 MIDI 스레드 하나가 부른다고 가정하고 만들어졌다).
        /// 녹음기가 먼저 받는다: 곡의 첫 음에서 녹음을 시작할 때, 그 음이 라우터 기록(상태)에 들어가기 전의 상태를 파일 앞에 넣는다.
        /// </summary>
        private void FeedShort(byte status, byte data1, byte data2)
        {
            lock (_feedLock)
            {
                _recorder.OnShort(status, data1, data2);
                _router.HandleShortMessage(status, data1, data2);
            }
        }

        private void FeedSysEx(byte[] data)
        {
            lock (_feedLock)
            {
                _recorder.OnSysEx(data);
                _router.HandleSysEx(data);
            }
        }

        private void OnPlayerClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_playerWin != null && _playerWin.IsVisible) _playerWin.Hide();
                else ShowPlayer();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("player open failed: " + ex);
                BtnPlayer.IsChecked = false;
                MessageBox.Show(this, Tr("플레이어를 열 수 없습니다") + ": " + ex.Message, "SPWare Wind Sound", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void ShowPlayer()
        {
            if (_playerWin == null)
            {
                var win = new PlayerWindow(_settings, CreatePlayerOutput, EnsureEnginesStartedForPlayer,
                    () => OnRecordToggle(this, new RoutedEventArgs()), () => _recorder.IsOn, Tr)
                {
                    Owner = this,
                    Icon = Icon,
                };
                win.IsVisibleChanged += (_, _) => BtnPlayer.IsChecked = win.IsVisible;
                win.Loaded += (_, _) => AuxWindowLoaded(win);
                PlacePlayer(win);
                _playerWin = win;
            }
            _playerWin.Show();
            if (_playerWin.WindowState == WindowState.Minimized) _playerWin.WindowState = WindowState.Normal;
            _playerWin.Activate();
        }

        /// <summary>저장된 위치가 화면 안이면 거기, 아니면 메인 창 옆(오른쪽 -> 왼쪽 -> 아래)에 놓는다.</summary>
        private void PlacePlayer(Window win)
        {
            var work = SystemParameters.WorkArea;
            double w = win.Width;
            if (_settings.PlayerLeft is double sl && _settings.PlayerTop is double st &&
                sl > work.Left - w + 80 && sl < work.Right - 80 && st >= work.Top - 5 && st < work.Bottom - 80)
            {
                win.Left = sl; win.Top = st;
                return;
            }
            double left = Left + ActualWidth + 8;
            if (left + w > work.Right) left = Left - w - 8;
            if (left < work.Left) left = Math.Max(work.Left, Math.Min(Left, work.Right - w));
            win.Left = left;
            win.Top = Math.Max(work.Top, Top);
        }

        /// <summary>플레이어가 앱 안의 소리 모듈로 내보낼 때, 켜진 모듈이 하나도 없으면 [시작]을 누른 것과 같이 켠다.</summary>
        private System.Threading.Tasks.Task EnsureEnginesStartedForPlayer()
        {
            if (_playerWin != null && !_playerWin.UsesInternalOutput) return System.Threading.Tasks.Task.CompletedTask;
            if (_starting) return _startAllTask;   // 이미 켜는 중: 그게 끝날 때까지 기다리게 한다
            if (_mt32.IsOpen || _cm32.IsOpen || _sc55.IsOpen) return System.Threading.Tasks.Task.CompletedTask;
            return StartAllAsync();
        }

        /// <summary>플레이어의 출력 만들기. 이름이 비어 있으면 앱 안의 소리 모듈, 아니면 그 이름의 시스템 MIDI 출력 장치.</summary>
        private IMidiOutput? CreatePlayerOutput(string deviceName)
        {
            if (string.IsNullOrEmpty(deviceName))
                return new RouterMidiOutput(FeedShort, FeedSysEx);
            int index = Array.IndexOf(RawMidiOut.ListDevices(), deviceName);
            if (index < 0) return null;
            return new DeviceMidiOutput(index);
        }
    }
}
