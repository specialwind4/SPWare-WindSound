using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using SPWare.VirtualSoundCanvas.Midi;

namespace SPWare.VirtualSoundCanvas.Player
{
    /// <summary>재생기가 MIDI를 내보내는 곳(내장 소리 모듈로 가는 라우터, 또는 시스템 MIDI 출력 장치).</summary>
    public interface IMidiOutput : IDisposable
    {
        void Short(byte status, byte d1, byte d2);
        void SysEx(byte[] data);
    }

    /// <summary>시스템 MIDI 출력 장치(loopMIDI, 하드웨어 모듈 등)로 내보낸다.</summary>
    public sealed class DeviceMidiOutput : IMidiOutput
    {
        private readonly RawMidiOut _out = new();
        private readonly object _lock = new();

        public DeviceMidiOutput(int deviceIndex) => _out.Open(deviceIndex);

        public void Short(byte status, byte d1, byte d2) { lock (_lock) _out.SendShort(status, d1, d2); }
        public void SysEx(byte[] data) { lock (_lock) _out.SendSysEx(data); }
        public void Dispose() { lock (_lock) _out.Dispose(); }
    }

    /// <summary>앱 안의 소리 모듈(MidiRouter)로 내보낸다. 가상 MIDI 입력으로 들어온 것과 똑같이 처리된다.</summary>
    public sealed class RouterMidiOutput : IMidiOutput
    {
        private readonly Action<byte, byte, byte> _short;
        private readonly Action<byte[]> _sysex;

        public RouterMidiOutput(Action<byte, byte, byte> shortMessage, Action<byte[]> sysex)
        {
            _short = shortMessage; _sysex = sysex;
        }

        public void Short(byte status, byte d1, byte d2) => _short(status, d1, d2);
        public void SysEx(byte[] data) => _sysex(data);
        public void Dispose() { }
    }

    public enum PlayState { Stopped, Playing, Paused }

    /// <summary>
    /// MIDI 파일 재생기. 전용 스레드가 곡 시각에 맞춰 이벤트를 내보낸다.
    /// 곡 시각 = (벽시계 경과 x 템포 배율). 템포 배율을 바꾸면 그 시점부터 새 배율로 이어진다(파일의 템포 맵은 그대로).
    /// </summary>
    public sealed class MidiFilePlayer : IDisposable
    {
        [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
        [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);

        private readonly object _lock = new();
        private readonly Thread _thread;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private volatile bool _quit;

        private IMidiOutput? _output;
        private SmfSequence? _seq;
        private PlayState _state = PlayState.Stopped;
        private int _index;               // 다음에 내보낼 이벤트
        private double _baseSong;         // 기준 시점의 곡 시각(초)
        private double _baseWall;         // 기준 시점의 벽시계(초)
        private double _speed = 1.0;
        private double _master = 1.0;     // 0..1, CC7에 곱한다

        private readonly int[] _chVolume = new int[16];
        private readonly bool[] _chVolumeSet = new bool[16];

        // ---- 화면(건반/레벨)에서 읽는 값. 재생 스레드가 쓰고 UI가 읽는다(정확한 동기화는 필요 없다).
        public readonly int[,] Held = new int[16, 128];
        public readonly float[] ChannelLevel = new float[16];
        /// <summary>채널별로 마지막에 내보낸 음색 번호와 뱅크(화면 표시용). 새 곡/되짚기 때 0으로 시작한다.</summary>
        public readonly int[] Program = new int[16];
        public readonly int[] BankMsb = new int[16];
        public readonly int[] BankLsb = new int[16];

        /// <summary>사용자가 고른 음색을 지금 바로 그 채널로 보낸다(곡이 이어서 음색을 바꾸면 곡이 이긴다).</summary>
        public void SendProgram(int channel, int program)
        {
            lock (_lock)
            {
                if (_output == null || channel < 0 || channel > 15) return;
                program = Math.Clamp(program, 0, 127);
                try { _output.Short((byte)(0xC0 | channel), (byte)program, 0); } catch { }
                Program[channel] = program;
            }
        }

        /// <summary>곡이 끝까지 재생되어 멈췄을 때(재생 스레드에서 발생).</summary>
        public event Action? Finished;

        public MidiFilePlayer()
        {
            for (int c = 0; c < 16; c++) _chVolume[c] = 100;
            _thread = new Thread(Run) { IsBackground = true, Name = "MidiFilePlayer", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        // ------------------------------------------------------------------ 상태

        public PlayState State { get { lock (_lock) return _state; } }
        public SmfSequence? Sequence { get { lock (_lock) return _seq; } }

        public double Speed
        {
            get { lock (_lock) return _speed; }
            set
            {
                lock (_lock)
                {
                    value = Math.Clamp(value, 0.25, 4.0);
                    RebaseLocked();
                    _speed = value;
                }
            }
        }

        /// <summary>0..1. 파일이 정한 채널 음량(CC7)에 곱해서 내보낸다.</summary>
        public double Master
        {
            get { lock (_lock) return _master; }
            set
            {
                lock (_lock)
                {
                    _master = Math.Clamp(value, 0, 1);
                    if (_state != PlayState.Stopped) SendAllVolumesLocked();
                }
            }
        }

        public double Position { get { lock (_lock) return PositionLocked(); } }

        private double Wall => _clock.Elapsed.TotalSeconds;

        private double PositionLocked()
        {
            if (_seq == null) return 0;
            double p = _state == PlayState.Playing ? _baseSong + (Wall - _baseWall) * _speed : _baseSong;
            return Math.Clamp(p, 0, _seq.Duration);
        }

        private void RebaseLocked()
        {
            if (_state == PlayState.Playing) { _baseSong = PositionLocked(); _baseWall = Wall; }
        }

        // ------------------------------------------------------------------ 출력

        /// <summary>내보낼 곳을 바꾼다. 재생 중이면 이전 출력의 소리를 먼저 끄고, 새 출력에 곡의 현재 설정을 다시 넣어 준다.</summary>
        public void SetOutput(IMidiOutput? output)
        {
            lock (_lock)
            {
                if (_output != null) { SilenceLocked(soundOff: true); }
                var old = _output;
                _output = output;
                if (_state != PlayState.Stopped && _seq != null && output != null) ChaseLocked(PositionLocked());
                try { old?.Dispose(); } catch { }
            }
        }

        // ------------------------------------------------------------------ 조작

        public void Load(SmfSequence seq)
        {
            lock (_lock)
            {
                if (_state != PlayState.Stopped) StopLocked();
                _seq = seq;
                _index = 0; _baseSong = 0;
                ResetVolumeState();
            }
        }

        public void Play()
        {
            lock (_lock)
            {
                if (_seq == null || _output == null) return;
                if (_state == PlayState.Playing) return;
                if (_state == PlayState.Stopped)
                {
                    // 곡 처음부터: 모든 채널 All Notes Off(CC123) - 라우터는 이것을 새 곡 구간의 시작으로 본다(원래 MidiPlayer도 이렇게 한다).
                    ResetVolumeState();
                    SendNotesOffAllLocked();
                    if (_baseSong > 0) ChaseLocked(_baseSong);   // 멈춘 채로 위치를 옮겨 둔 경우: 거기서부터
                    else _index = 0;
                }
                _baseWall = Wall;
                _state = PlayState.Playing;
            }
        }

        public void Pause()
        {
            lock (_lock)
            {
                if (_state != PlayState.Playing) return;
                _baseSong = PositionLocked();
                _state = PlayState.Paused;
                SilenceLocked(soundOff: true);
            }
        }

        public void Stop()
        {
            lock (_lock) StopLocked();
        }

        private void StopLocked()
        {
            bool wasActive = _state != PlayState.Stopped;
            _state = PlayState.Stopped;
            _index = 0; _baseSong = 0;
            if (wasActive) { SilenceLocked(soundOff: true); SendNotesOffAllLocked(); }
            ClearDisplay();
        }

        /// <summary>곡 안의 위치(초)로 건너뛴다. 건너뛴 구간의 음색/컨트롤러/SysEx 설정은 빠짐없이 다시 보낸다(소리가 달라지지 않도록).</summary>
        public void Seek(double seconds)
        {
            lock (_lock)
            {
                if (_seq == null) return;
                seconds = Math.Clamp(seconds, 0, _seq.Duration);
                bool active = _state != PlayState.Stopped;
                if (active) SilenceLocked(soundOff: true);
                ClearDisplay();
                if (_output != null && active) ChaseLocked(seconds);
                else { _index = IndexAt(seconds); }
                _baseSong = seconds;
                _baseWall = Wall;
            }
        }

        // ------------------------------------------------------------------ 내부

        private void ResetVolumeState()
        {
            for (int c = 0; c < 16; c++) { _chVolume[c] = 100; _chVolumeSet[c] = false; }
        }

        private void ClearDisplay()
        {
            Array.Clear(Held, 0, Held.Length);
            Array.Clear(ChannelLevel, 0, ChannelLevel.Length);
        }

        private int IndexAt(double seconds)
        {
            var ev = _seq!.Events;
            int lo = 0, hi = ev.Length;
            while (lo < hi) { int mid = (lo + hi) / 2; if (ev[mid].Time < seconds) lo = mid + 1; else hi = mid; }
            return lo;
        }

        private byte Scaled(int channel, int value) =>
            (byte)Math.Clamp((int)Math.Round(value * _master), 0, 127);

        private void SendAllVolumesLocked()
        {
            if (_output == null) return;
            for (int c = 0; c < 16; c++)
                if (_chVolumeSet[c] || _master < 0.999)
                    _output.Short((byte)(0xB0 | c), 7, Scaled(c, _chVolume[c]));
        }

        private void SendNotesOffAllLocked()
        {
            if (_output == null) return;
            for (int c = 0; c < 16; c++) _output.Short((byte)(0xB0 | c), 123, 0);
        }

        /// <summary>소리를 끈다. All Notes Off(CC123)는 라우터가 새 곡의 시작으로 보므로 여기서는 쓰지 않고 All Sound Off(CC120)와 서스테인 해제를 쓴다.</summary>
        private void SilenceLocked(bool soundOff)
        {
            if (_output == null) return;
            for (int c = 0; c < 16; c++)
            {
                if (soundOff) _output.Short((byte)(0xB0 | c), 120, 0);
                _output.Short((byte)(0xB0 | c), 64, 0);
            }
        }

        /// <summary>곡의 시작부터 target까지 건너뛴 이벤트 중 상태를 만드는 것(SysEx, 음색, 컨트롤러, 벤드)만 원래 순서대로 보내고, 그 다음부터 재생하도록 위치를 맞춘다.</summary>
        private void ChaseLocked(double target)
        {
            if (_seq == null || _output == null) return;
            var ev = _seq.Events;
            int end = IndexAt(target);
            // 앞서 재생하며 남은 컨트롤러 상태를 기본값으로 되돌린 뒤(채널 음량 100, 팬 중앙 등) 곡의 설정을 다시 넣는다.
            for (int c = 0; c < 16; c++)
            {
                _output.Short((byte)(0xB0 | c), 121, 0);
                _chVolume[c] = 100; _chVolumeSet[c] = false;
                _output.Short((byte)(0xB0 | c), 7, Scaled(c, 100));
                _output.Short((byte)(0xB0 | c), 10, 64);
                Program[c] = 0; BankMsb[c] = 0; BankLsb[c] = 0;
            }
            var keep = new List<int>();
            var lastOf = new Dictionary<int, int>();   // (채널, 종류, 컨트롤러) -> 마지막 이벤트 번호
            for (int i = 0; i < end; i++)
            {
                var e = ev[i];
                if (e.SysEx != null) { keep.Add(i); continue; }
                int type = e.Status & 0xF0, ch = e.Status & 0x0F;
                int key;
                if (type == 0xB0)
                {
                    if (e.D1 == 123 || e.D1 == 120) continue;   // 모두 끄기 신호는 되짚지 않는다
                    key = (ch << 16) | (0xB0 << 8) | e.D1;
                }
                else if (type == 0xC0) key = (ch << 16) | (0xC0 << 8);
                else if (type == 0xE0) key = (ch << 16) | (0xE0 << 8);
                else if (type == 0xD0) key = (ch << 16) | (0xD0 << 8);
                else continue;                                 // 노트는 되짚지 않는다
                lastOf[key] = i;
            }
            keep.AddRange(lastOf.Values);
            keep.Sort();
            foreach (int i in keep)
            {
                var e = ev[i];
                if (e.SysEx != null) { _output.SysEx(e.SysEx); continue; }
                SendEventLocked(e, display: false);
            }
            _index = end;
            // 채널 음량은 마스터에 맞춰 다시 넣는다(되짚은 값이 마스터 적용 전이므로 위 SendEventLocked가 이미 스케일했다).
        }

        private void SendEventLocked(in SmfEvent e, bool display)
        {
            var o = _output;
            if (o == null) return;
            if (e.SysEx != null) { o.SysEx(e.SysEx); return; }
            int type = e.Status & 0xF0, ch = e.Status & 0x0F;
            byte d2 = e.D2;
            if (type == 0xB0 && e.D1 == 7)
            {
                _chVolume[ch] = e.D2; _chVolumeSet[ch] = true;
                d2 = Scaled(ch, e.D2);
            }
            if (type == 0xC0) Program[ch] = e.D1;
            else if (type == 0xB0) { if (e.D1 == 0) BankMsb[ch] = e.D2; else if (e.D1 == 32) BankLsb[ch] = e.D2; }
            o.Short(e.Status, e.D1, d2);
            if (!display) return;
            if (type == 0x90 && e.D2 > 0)
            {
                Held[ch, e.D1]++;
                ChannelLevel[ch] = Math.Max(ChannelLevel[ch], e.D2 / 127f);
            }
            else if (type == 0x80 || type == 0x90)
            {
                if (Held[ch, e.D1] > 0) Held[ch, e.D1]--;
            }
            else if (type == 0xB0 && (e.D1 == 120 || e.D1 == 123))
            {
                for (int n = 0; n < 128; n++) Held[ch, n] = 0;
            }
        }

        // ------------------------------------------------------------------ 재생 스레드

        private void Run()
        {
            timeBeginPeriod(1);
            try
            {
                while (!_quit)
                {
                    double waitMs = 15;
                    bool finished = false;
                    lock (_lock)
                    {
                        if (_state == PlayState.Playing && _seq != null)
                        {
                            double now = PositionLocked();
                            var ev = _seq.Events;
                            // 몰려 있는 이벤트는 한꺼번에(밀렸을 때 따라잡는다). 한 번에 너무 오래 잠그지 않도록 상한을 둔다.
                            int guard = 0;
                            while (_index < ev.Length && ev[_index].Time <= now && guard++ < 4096)
                            {
                                // 출력 쪽(소리 모듈, 장치)의 예외가 재생 스레드와 앱을 죽이지 않게 한다. 그 이벤트는 건너뛴다.
                                try { SendEventLocked(ev[_index], display: true); } catch { }
                                _index++;
                            }
                            if (_index >= ev.Length && now >= _seq.Duration - 1e-9)
                            {
                                _state = PlayState.Stopped;
                                _index = 0; _baseSong = 0;
                                SilenceLocked(soundOff: false);
                                SendNotesOffAllLocked();
                                ClearDisplay();
                                finished = true;
                            }
                            else if (_index < ev.Length)
                            {
                                waitMs = (ev[_index].Time - now) / _speed * 1000.0;
                            }
                            else waitMs = Math.Max(1, (_seq.Duration - now) / _speed * 1000.0);
                        }
                    }
                    if (finished) { try { Finished?.Invoke(); } catch { } continue; }
                    if (waitMs > 2) Thread.Sleep((int)Math.Min(waitMs - 1, 15));
                    else if (waitMs > 0.3) Thread.Sleep(1);
                    else Thread.Yield();
                }
            }
            finally { timeEndPeriod(1); }
        }

        public void Dispose()
        {
            _quit = true;
            try { _thread.Join(500); } catch { }
            lock (_lock)
            {
                if (_state != PlayState.Stopped) StopLocked();
                try { _output?.Dispose(); } catch { }
                _output = null;
            }
        }
    }
}
