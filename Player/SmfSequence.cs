using System;
using System.Collections.Generic;
using System.IO;
using SPWare.VirtualSoundCanvas.Midi;

namespace SPWare.VirtualSoundCanvas.Player
{
    /// <summary>재생할 MIDI 이벤트 하나(트랙을 시간순으로 합친 것). 채널 메시지이면 Status/D1/D2, SysEx이면 SysEx(F0 ... F7).</summary>
    public readonly struct SmfEvent
    {
        public readonly double Time;     // 곡 시작부터의 초(템포 맵 적용, 사용자 템포 배율은 적용 전)
        public readonly long Tick;
        public readonly byte Status, D1, D2;
        public readonly byte[]? SysEx;

        public SmfEvent(double time, long tick, byte status, byte d1, byte d2, byte[]? sysex)
        {
            Time = time; Tick = tick; Status = status; D1 = d1; D2 = d2; SysEx = sysex;
        }
    }

    /// <summary>표준 MIDI 파일(SMF 0/1/2, RMID 포장 포함) 하나를 읽어 둔 것.</summary>
    public sealed class SmfSequence
    {
        public string Path { get; private set; } = "";
        public string Name => System.IO.Path.GetFileNameWithoutExtension(Path);
        public int Format { get; private set; }
        public int TrackCount { get; private set; }
        /// <summary>PPQN(박자당 틱). SMPTE 시간 방식이면 0.</summary>
        public int Ppqn { get; private set; }
        public SmfEvent[] Events { get; private set; } = Array.Empty<SmfEvent>();
        public double Duration { get; private set; }
        public long TotalTicks { get; private set; }
        /// <summary>곡 앞부분의 SysEx로 알아낸 종류(알 수 없으면 Custom).</summary>
        public MidiKind Kind { get; private set; } = MidiKind.Custom;

        private (long tick, double time, double usPerQuarter)[] _tempo = Array.Empty<(long, double, double)>();
        private (long tick, int num, int den)[] _sigs = Array.Empty<(long, int, int)>();
        private double _smpteSecPerTick;

        public int FirstSigNum => _sigs.Length > 0 ? _sigs[0].num : 4;
        public int FirstSigDen => _sigs.Length > 0 ? _sigs[0].den : 4;

        // ------------------------------------------------------------------

        public static SmfSequence Load(string path)
        {
            var data = File.ReadAllBytes(path);
            var seq = new SmfSequence { Path = path };
            seq.Parse(data);
            return seq;
        }

        private sealed class RawEvent
        {
            public long Tick; public int Track; public int Seq;
            public byte Status, D1, D2; public byte[]? SysEx;
        }

        private void Parse(byte[] d)
        {
            // RMID(RIFF) 포장이나 앞에 붙은 쓰레기 바이트가 있어도 MThd를 찾아서 읽는다.
            int pos = -1;
            for (int i = 0; i + 4 <= d.Length && i < 1 << 16; i++)
                if (d[i] == 'M' && d[i + 1] == 'T' && d[i + 2] == 'h' && d[i + 3] == 'd') { pos = i; break; }
            if (pos < 0) throw new InvalidDataException("MIDI 파일이 아닙니다 (MThd 없음)");

            int hdrLen = ReadBE32(d, pos + 4);
            if (hdrLen < 6 || pos + 8 + hdrLen > d.Length) throw new InvalidDataException("MIDI 파일 머리가 깨졌습니다");
            Format = ReadBE16(d, pos + 8);
            int ntrks = ReadBE16(d, pos + 10);
            int division = ReadBE16(d, pos + 12);
            pos += 8 + hdrLen;

            if ((division & 0x8000) != 0)
            {
                int fps = 256 - (division >> 8);   // 음수로 저장된 프레임 수(-24, -25, -29, -30)
                if (fps == 29) fps = 30;           // 29.97 드롭 프레임은 근사
                int tpf = division & 0xFF;
                if (fps <= 0 || tpf <= 0) throw new InvalidDataException("지원하지 않는 시간 구분");
                _smpteSecPerTick = 1.0 / (fps * tpf);
                Ppqn = 0;
            }
            else
            {
                if (division == 0) throw new InvalidDataException("시간 구분이 0입니다");
                Ppqn = division;
            }

            var raw = new List<RawEvent>(4096);
            var tempos = new List<(long tick, double us)>();
            var sigs = new List<(long tick, int num, int den)>();
            int seq = 0, tracksRead = 0;

            for (int t = 0; t < ntrks && pos + 8 <= d.Length; t++)
            {
                // MTrk가 아닌 덩어리는 건너뛴다.
                bool isTrack = d[pos] == 'M' && d[pos + 1] == 'T' && d[pos + 2] == 'r' && d[pos + 3] == 'k';
                long len = (uint)ReadBE32(d, pos + 4);
                int start = pos + 8;
                long end = Math.Min(start + len, d.Length);   // 길이가 틀린 파일(잘림)은 있는 데까지만
                pos = (int)Math.Min(end, d.Length);
                if (!isTrack) { t--; if (pos >= d.Length) break; continue; }
                tracksRead++;
                ParseTrack(d, start, (int)end, t, raw, tempos, sigs, ref seq);
            }
            TrackCount = tracksRead;
            if (raw.Count == 0 && tracksRead == 0) throw new InvalidDataException("트랙이 없습니다");

            // 시간순으로 합친다. 같은 틱에서는 트랙 번호, 그다음 원래 순서를 지킨다(노트 오프가 같은 틱의 노트 온보다 먼저 오도록 한 번 더 정렬).
            raw.Sort((a, b) =>
            {
                int c = a.Tick.CompareTo(b.Tick);
                if (c != 0) return c;
                int ao = Order(a), bo = Order(b);
                if (ao != bo) return ao.CompareTo(bo);
                c = a.Track.CompareTo(b.Track);
                return c != 0 ? c : a.Seq.CompareTo(b.Seq);
            });

            // 템포 맵(틱 -> 초)
            tempos.Sort((a, b) => a.tick.CompareTo(b.tick));
            var map = new List<(long tick, double time, double us)>();
            double curUs = 500000; double curTime = 0; long curTick = 0;
            map.Add((0, 0, curUs));
            foreach (var (tick, us) in tempos)
            {
                curTime += TicksToSeconds(tick - curTick, curUs);
                curTick = tick; curUs = us;
                if (tick == 0) map[0] = (0, 0, us); else map.Add((tick, curTime, us));
            }
            _tempo = map.ToArray();
            sigs.Sort((a, b) => a.tick.CompareTo(b.tick));
            _sigs = sigs.ToArray();

            var ev = new SmfEvent[raw.Count];
            long maxTick = 0;
            for (int i = 0; i < raw.Count; i++)
            {
                var r = raw[i];
                ev[i] = new SmfEvent(TickToTime(r.Tick), r.Tick, r.Status, r.D1, r.D2, r.SysEx);
                if (r.Tick > maxTick) maxTick = r.Tick;
            }
            Events = ev;
            TotalTicks = maxTick;
            Duration = ev.Length > 0 ? ev[^1].Time : 0;

            // 곡 종류: 앞쪽 SysEx 몇 개를 본다.
            int seen = 0;
            foreach (var e in ev)
            {
                if (e.SysEx == null) continue;
                var k = MidiKindDetector.Detect(e.SysEx);
                if (k != MidiKind.Custom) Kind = k;
                if (++seen > 16) break;
            }
        }

        /// <summary>같은 틱 안의 순서: 노트 오프 -> 설정류 -> 노트 온.</summary>
        private static int Order(RawEvent e)
        {
            if (e.SysEx != null) return 1;
            int type = e.Status & 0xF0;
            if (type == 0x80 || (type == 0x90 && e.D2 == 0)) return 0;
            if (type == 0x90) return 2;
            return 1;
        }

        private void ParseTrack(byte[] d, int p, int end, int track, List<RawEvent> raw,
            List<(long tick, double us)> tempos, List<(long tick, int num, int den)> sigs, ref int seq)
        {
            long tick = 0;
            byte running = 0;
            byte[]? pendingSysex = null;
            while (p < end)
            {
                // delta time
                long delta = 0; int n = 0;
                while (p < end)
                {
                    byte b = d[p++];
                    delta = (delta << 7) | (uint)(b & 0x7F);
                    if ((b & 0x80) == 0) break;
                    if (++n > 4) break;
                }
                tick += delta;
                if (p >= end) break;

                byte status = d[p];
                if (status < 0x80)
                {
                    if (running == 0) { p++; continue; }   // 상태 없는 데이터: 건너뜀
                    status = running;
                }
                else
                {
                    p++;
                    if (status < 0xF0) running = status;
                    else if (status != 0xF7 && status != 0xF0 && status != 0xFF) running = 0;
                }

                if (status == 0xFF)
                {
                    if (p >= end) break;
                    byte type = d[p++];
                    int len = ReadVlq(d, ref p, end);
                    if (len < 0 || p + len > end) break;
                    if (type == 0x51 && len == 3)
                        tempos.Add((tick, (d[p] << 16) | (d[p + 1] << 8) | d[p + 2]));
                    else if (type == 0x58 && len >= 2)
                        sigs.Add((tick, d[p], 1 << Math.Min((int)d[p + 1], 7)));
                    p += len;
                    if (type == 0x2F) break;   // End of Track
                }
                else if (status == 0xF0 || status == 0xF7)
                {
                    int len = ReadVlq(d, ref p, end);
                    if (len < 0 || p + len > end) break;
                    if (status == 0xF0)
                    {
                        var buf = new byte[len + 1];
                        buf[0] = 0xF0;
                        Array.Copy(d, p, buf, 1, len);
                        if (len > 0 && buf[^1] == 0xF7)
                            raw.Add(new RawEvent { Tick = tick, Track = track, Seq = seq++, SysEx = buf });
                        // F7로 안 끝나면 뒤에 F7 이어붙임 패킷이 오는 형식인데, 이어 붙이는 쪽도 아래에서 처리한다.
                        else pendingSysex = buf;
                    }
                    else if (pendingSysex != null)
                    {
                        var joined = new byte[pendingSysex.Length + len];
                        Array.Copy(pendingSysex, joined, pendingSysex.Length);
                        Array.Copy(d, p, joined, pendingSysex.Length, len);
                        if (joined.Length > 0 && joined[^1] == 0xF7)
                        {
                            raw.Add(new RawEvent { Tick = tick, Track = track, Seq = seq++, SysEx = joined });
                            pendingSysex = null;
                        }
                        else pendingSysex = joined;
                    }
                    p += len;
                }
                else
                {
                    int type = status & 0xF0;
                    int need = (type == 0xC0 || type == 0xD0) ? 1 : 2;
                    if (p + need > end) break;
                    byte d1 = d[p], d2 = need == 2 ? d[p + 1] : (byte)0;
                    p += need;
                    // 데이터 바이트는 7비트. 깨진 값은 잘라 낸다.
                    raw.Add(new RawEvent { Tick = tick, Track = track, Seq = seq++, Status = status, D1 = (byte)(d1 & 0x7F), D2 = (byte)(d2 & 0x7F) });
                }
            }
        }

        // ------------------------------------------------------------------ 시간 변환

        private double TicksToSeconds(long ticks, double usPerQuarter) =>
            Ppqn > 0 ? ticks * usPerQuarter / 1_000_000.0 / Ppqn : ticks * _smpteSecPerTick;

        public double TickToTime(long tick)
        {
            if (Ppqn == 0) return tick * _smpteSecPerTick;
            int lo = 0, hi = _tempo.Length - 1;
            while (lo < hi) { int mid = (lo + hi + 1) / 2; if (_tempo[mid].tick <= tick) lo = mid; else hi = mid - 1; }
            var t = _tempo[lo];
            return t.time + TicksToSeconds(tick - t.tick, t.usPerQuarter);
        }

        /// <summary>곡 시간(초)에서 틱 위치.</summary>
        public long TimeToTick(double time)
        {
            if (time <= 0) return 0;
            if (Ppqn == 0) return (long)(time / _smpteSecPerTick);
            int lo = 0, hi = _tempo.Length - 1;
            while (lo < hi) { int mid = (lo + hi + 1) / 2; if (_tempo[mid].time <= time) lo = mid; else hi = mid - 1; }
            var t = _tempo[lo];
            return t.tick + (long)((time - t.time) * 1_000_000.0 * Ppqn / t.usPerQuarter);
        }

        /// <summary>그 시각의 템포(BPM). SMPTE 방식이면 0.</summary>
        public double BpmAt(double time)
        {
            if (Ppqn == 0) return 0;
            int lo = 0, hi = _tempo.Length - 1;
            while (lo < hi) { int mid = (lo + hi + 1) / 2; if (_tempo[mid].time <= time) lo = mid; else hi = mid - 1; }
            return 60_000_000.0 / _tempo[lo].usPerQuarter;
        }

        /// <summary>그 시각의 (마디, 박, 틱) - 마디와 박은 1부터, 틱은 0부터. 박자표 변화도 따라간다. SMPTE 방식이면 (1,1,0).</summary>
        public (int bar, int beat, int tick) BarBeatAt(double time)
        {
            if (Ppqn == 0) return (1, 1, 0);
            long pos = TimeToTick(time);
            int bar = 1, num = 4, den = 4;
            long segStart = 0;
            foreach (var sg in _sigs)
            {
                if (sg.tick <= 0) { num = sg.num; den = sg.den; continue; }
                if (sg.tick > pos) break;
                long bt = Math.Max(1, (long)num * 4 * Ppqn / den);
                bar += (int)((sg.tick - segStart + bt - 1) / bt);   // 마디 중간에서 박자표가 바뀌면 그 마디까지 센다(근사)
                segStart = sg.tick; num = sg.num; den = sg.den;
            }
            long barTicks = Math.Max(1, (long)num * 4 * Ppqn / den);
            long beatTicks = Math.Max(1, 4L * Ppqn / den);
            long rel = pos - segStart;
            bar += (int)(rel / barTicks);
            long rem = rel % barTicks;
            return (bar, (int)(rem / beatTicks) + 1, (int)(rem % beatTicks));
        }

        // ------------------------------------------------------------------ 바이트 도우미

        private static int ReadBE32(byte[] d, int p) => (d[p] << 24) | (d[p + 1] << 16) | (d[p + 2] << 8) | d[p + 3];
        private static int ReadBE16(byte[] d, int p) => (d[p] << 8) | d[p + 1];

        private static int ReadVlq(byte[] d, ref int p, int end)
        {
            int v = 0, n = 0;
            while (p < end)
            {
                byte b = d[p++];
                v = (v << 7) | (b & 0x7F);
                if ((b & 0x80) == 0) return v;
                if (++n > 4) return -1;
            }
            return -1;
        }
    }
}
