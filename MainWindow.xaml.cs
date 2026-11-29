using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using NAudio.Wave;
using SPWare.VirtualSoundCanvas.Audio;
using SPWare.VirtualSoundCanvas.Config;
using SPWare.VirtualSoundCanvas.Engines;
using SPWare.VirtualSoundCanvas.Localization;
using SPWare.VirtualSoundCanvas.Midi;

namespace SPWare.VirtualSoundCanvas
{
    public partial class MainWindow : Window
    {
        private readonly MidiRouter _router = new();
        private readonly Mt32Engine _mt32 = new();
        // CM-32L은 MT-32와 같은 엔진 코드지만 따로 한 개를 더 돌린다(두 장치를 동시에 쓸 수 있다). ROM 세트는 CM-32L 고정.
        private readonly Mt32Engine _cm32 = new("SPE3L (mt32emu)") { RomSet = Mt32RomSet.Cm32L };
        private readonly Sc55Engine _sc55 = new();
        private RawMidiIn? _midiIn;
        private int _midiInIndex = -1;   // _midiIn이 연결된 장치 번호(열기에 성공했을 때만 기록)

        // 엔진들이 만든 소리를 실제 스피커로 내보내는 부분.
        private readonly EngineAudioMixer _mixer = new();
        private WasapiOut? _audioOutput;
        private readonly DispatcherTimer _displayPollTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
        private readonly Recording.SongRecorder _recorder = new();   // 듣고 있는 음악을 MIDI 파일 / MP3로 저장

        private readonly AppSettings _settings;
        /// <summary>창이 내용에 맞춰 늘어나는 최대 높이(DIP). 설정을 다 펴면 이보다 길어져서 스크롤이 생긴다.</summary>
        private const double MaxWindowHeight = 860;

        private bool _uiReady; // 설정 로드 중에 이벤트가 튀는 걸 막습니다
        private bool _skipTabSwitchOnce; // 시작할 때 저장된 MIDI 종류를 복원하는 첫 변경은 화면 탭을 바꾸지 않는다(마지막으로 보던 탭 유지)
        private bool _applyingKind; // 종류를 적용하면서 콤보를 바꿀 때, 그 변경을 '직접 설정'으로 오해하지 않게

        public MainWindow()
        {
            InitializeComponent();
            _settings = AppSettings.Load();
            MigrateOldCm32Settings();
            Loc.Init(_settings.Language);   // 화면 언어는 시작할 때 한 번 정한다
            Loc.TranslateTree(this);        // XAML의 글자를 영어로(한국어면 아무 일도 안 함)
            Title = $"SPWare Wind Sound v{UpdateChecker.CurrentVersion()}";   // 창 제목에 버전 표시(버전은 어셈블리에서 읽는다)
            RestoreWindowSize();
            InitChrome();   // 다크 타이틀바 + 배율(창 폭에서 정해짐). MaxHeight(내용이 이보다 길면 스크롤)도 여기서 정한다
            SetupSections();

            Loaded += (_, _) =>
            {
                Loc.TranslateVisualTree(this); // 템플릿이 만든 요소(화살표 버튼 툴팁 등)
                PopulateDevices();
                ApplySettingsToUi();
                _uiReady = true;
                StartUpdateCheck();      // 새 버전 안내(백그라운드, 인터넷이 없으면 조용히 포기)
                if (_settings.AutoStart) _ = StartAllAsync();
            };

            _router.RegisterEngine(_mt32);
            _router.RegisterEngine(_cm32);
            _router.RegisterEngine(_sc55);

            // 믹서에도 등록해야 실제로 소리가 납니다 (라우터 등록과는 별개).
            // 엔진별 기본 크기 보정(§2.64): 같은 피아노 코드를 엔진에 넣어 잰 값(SPE3 -28.9 / SPE5 -35.3 dBFS)을
            // 공통 목표 -33.0 dBFS에 맞춘다(메인 버전과 같은 값이라 두 버전의 소리 크기가 같다).
            _mixer.AddEngine(_mt32, 0.624f);  // -4.1 dB
            _mixer.AddEngine(_cm32, 0.624f);  // CM-32L: MT-32와 같은 엔진 코드라 같은 보정
            _mixer.AddEngine(_sc55, 1.303f);  // +2.3 dB

            // --- 화면 배선 ---
            // MT-32와 CM-32L은 서로 따로 도는 엔진이라 패널, 노브, 슬라이더도 각각 자기 엔진에만 이어진다.
            _mt32.LcdTextChanged += (_, text) =>
            {
                Mt32Panel.OnEngineLcdTextChanged(this, text);
                // MT-32 패널이 파트 음량 모드일 때의 문구("PART 1 VOL: 50")는 마스터 볼륨이 아니다.
                if (!Mt32Panel.IsPartVolumeMode) ShowMt32VolumeInSlider(Mt32Panel.MasterVolume);   // 게임이 바꾼 볼륨도 설정 슬라이더에 보인다
            };
            _cm32.LcdTextChanged += (_, text) =>
            {
                // CM-32L에는 액정이 없어서 볼륨 값만 따라간다.
                Cm32Panel.OnEngineLcdTextChanged(this, text);
                ShowCm32VolumeInSlider(Cm32Panel.MasterVolume);
            };
            Mt32Panel.Attach(_router, _mt32);
            Cm32Panel.Attach(_router, _cm32);   // MIDI MESSAGE 램프는 CM-32L 엔진으로 가는 노트에만 깜박인다
            // MT-32 패널의 SELECT/VOLUME 노브 = MT-32 마스터 볼륨(SysEx). 액정의 Vol 값도 같이 바뀐다.
            // 설정의 "MT-32" 슬라이더도 이 마스터 볼륨과 같이 움직인다(SC-55/SC-88 노브와 슬라이더처럼, 양방향). CM-32L도 마찬가지.
            Mt32Panel.MasterVolumeChanged += v => { _mt32.SetMasterVolume(v); ShowMt32VolumeInSlider(v); };
            Cm32Panel.PowerToggleRequested += OnCm32PowerToggle;
            Cm32Panel.MasterVolumeChanged += v => { _cm32.SetMasterVolume(v); ShowCm32VolumeInSlider(v); };
            // PART로 고른 파트의 음량(VOLUME 버튼 + 노브), 그리고 그때 액정에 띄우는 안내 문구
            Mt32Panel.PartVolumeChanged += (part, v) => _mt32.SetPartVolume(part, v);
            Mt32Panel.CustomMessageRequested += msg => _mt32.ShowCustomMessage(msg);
            // RESET: Munt 초기화 후 노브 값으로 마스터 볼륨을 다시 맞춘다
            Mt32Panel.ResetRequested += () =>
            {
                _mt32.Reset();
                _mt32.SetMasterVolume(Mt32Panel.MasterVolume);
                Log("SPE3 리셋");
            };
            Sc55Panel.Attach(_router, _sc55);
            // 패널의 VOLUME 노브를 돌리면 SPE5 음량 슬라이더가 따라가고, 슬라이더를 움직이면 노브도 돌아간다
            Sc55Panel.VolumeKnobChanged += v =>
            {
                if (Math.Abs(Sc55VolumeSlider.Value - v * 100) > 0.01) Sc55VolumeSlider.Value = v * 100;
            };
            EngineCombo.ItemsSource = EngineDisplayOrder.Select(i => EngineByIndex(i).Name).ToArray();   // 목록에는 CM-32L이 맨 위, 저장되는 엔진 번호는 그대로
            EngineCombo.SelectedIndex = 0;
            ChannelCombo.ItemsSource = Enumerable.Range(0, 16);
            ChannelCombo.SelectedIndex = 0;

            RomSetCombo.ItemsSource = new[] { Loc.T("구형 MT-32 (1987, v1.07)"), Loc.T("신형 MT-32 (1988, patched)") };
            RomSetCombo.SelectionChanged += OnRomSetChanged;
            RomSetCombo.SelectedIndex = Math.Clamp(_settings.Mt32RomSetIndex, 0, 1);

            DefaultEngineCombo.ItemsSource = EngineDisplayOrder.Select(i => EngineByIndex(i).Name).ToArray();   // 목록에는 CM-32L이 맨 위, 저장되는 엔진 번호는 그대로
            DefaultEngineCombo.SelectionChanged += (_, _) =>
            {
                int i = EngineIndexAtRow(DefaultEngineCombo.SelectedIndex);
                var previousEngine = _router.ActiveEngine;
                var newEngine = EngineByIndex(i);
                _router.ActiveEngine = newEngine;
                // 재생 도중 사용자가 기본 엔진을 바꾸면 새 엔진이 곡의 설정(SysEx, 음색/음량/이펙트)을 이어받게 한다
                if (_uiReady && !_applyingKind && !ReferenceEquals(previousEngine, newEngine)) _router.ReplayStateTo(newEngine);
                if (_uiReady) _settings.DefaultEngineIndex = i;
                if (_uiReady && !_applyingKind) MarkCustomFromUi();
            };

            // ---- MIDI 종류(프리셋) + 자동 감지 ----
            _router.KindToEngine = kind => kind switch
            {
                MidiKind.Mt32 => _mt32,
                MidiKind.GmGs => _sc55,
                MidiKind.Cm32 => _cm32,
                _ => null,
            };
            // 진단용 MIDI 기록: 설정 폴더에 midi_trace.on 파일이 있을 때만 midi_trace.log에 남긴다(평소에는 꺼져 있다).
            try
            {
                string dir = System.IO.Path.GetDirectoryName(Config.AppSettings.SettingsPath)!;
                if (System.IO.File.Exists(System.IO.Path.Combine(dir, "midi_trace.on")))
                {
                    _traceWriter = new System.IO.StreamWriter(System.IO.Path.Combine(dir, "midi_trace.log"), append: true, new System.Text.UTF8Encoding(false)) { AutoFlush = true };
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    _traceWriter.WriteLine($"==== {DateTime.Now:yyyy-MM-dd HH:mm:ss} trace start");
                    _router.Trace = line => { lock (_traceWriter) _traceWriter.WriteLine($"{clock.ElapsedMilliseconds,9} {line}"); };
                }
            }
            catch { _router.Trace = null; }
            // 지난번에 꺼질 때(또는 다른 버전 앱이 꺼질 때) 저장된 곡 설정을 불러온다. 엔진이 열리면 RestoreTo가 그 엔진에 보낸다.
            try { var savedState = MidiStateStore.Load(); if (savedState != null) _router.ImportState(savedState, TimeSpan.FromHours(12)); } catch { }
            _router.KindChanged += (_, e) =>
                Dispatcher.BeginInvoke(new Action(() => OnKindChanged(e.kind, e.automatic)));
            var kindNames = new[]   // MidiKind 숫자 순서
            {
                Loc.T("직접 설정"),
                Loc.T("SPE3 (MT-32 계열 게임 음악)"),
                Loc.T("GM · GS (SC-55 계열)"),
                Loc.T("SPE3L (CM-32L 계열 게임 음악)"),
            };
            KindCombo.ItemsSource = KindDisplayOrder.Select(k => kindNames[k]).ToArray();   // 목록에는 CM-32L이 위쪽, 저장되는 종류 번호는 그대로
            KindCombo.SelectedIndex = 0;
            KindCombo.SelectionChanged += OnKindComboChanged;
            AutoKindCheck.Checked += (_, _) => _router.AutoDetectKind = true;
            AutoKindCheck.Unchecked += (_, _) => _router.AutoDetectKind = false;

            BuildEngineTabs();

            // 엔진들이 LCD 텍스트를 실제로 내주는 경우에만 의미가 있고, 못 내면
            // Poll 메서드들이 즉시 리턴하므로 항상 켜둬도 부담이 없습니다.
            // (MIDI 메시지마다 읽지 않고 여기서 주기적으로만 읽는 게 핵심입니다.)
            // --- 녹음 배선: MIDI는 받는 자리(StartMidiInput)에서, 소리는 믹서에서, 곡이 바뀌는 신호는 라우터에서 받는다 ---
            _recorder.StateSnapshot = held => _router.SnapshotStateMessages(held);
            _recorder.Message += text => Dispatcher.BeginInvoke(new Action(() => Log(text)));
            _router.SongStartMarker += _recorder.OnMarker;
            _mixer.RecordTap = _recorder.OnAudio;
            RecordModeCombo.ItemsSource = new[]
            {
                L("곡 단위 자동 저장 (곡이 끝나거나 반복되면 한 곡씩)"),
                L("수동 (녹음을 누른 때부터 정지할 때까지 그대로)"),
            };

            _displayPollTimer.Tick += (_, _) =>
            {
                _recorder.Tick();
                UpdateRecordUi();
                if (++_stateSaveTick >= 30) { _stateSaveTick = 0; SaveMidiStateAsync(); }
                _mt32.PollDisplayState();
                _cm32.PollDisplayState();
                Cm32Panel.SetPowered(_cm32.IsOpen);   // POWER 램프: 엔진이 열려 있으면 켜짐
                _sc55.PollStatusText();
            };
            _displayPollTimer.Start();
        }

        // ---------------------------------------------------------------
        // 접었다 펼 수 있는 설정 섹션
        // ---------------------------------------------------------------

        // ---------------------------------------------------------------
        // 창 크기 기억
        // ---------------------------------------------------------------

        /// <summary>
        /// 지난번에 늘려 둔 폭(과 사용자가 직접 정한 높이)을 되살린다. 최소 폭보다 작거나 화면보다 크면 잘라서 쓴다.
        /// 높이는 사용자가 직접 정한 경우에만 저장/복원한다: 그렇지 않으면 내용에 맞춰 자동으로 줄고 느는 기본 동작을 유지한다.
        /// </summary>
        private void RestoreWindowSize()
        {
            var work = SystemParameters.WorkArea;
            if (_settings.WindowScale > 0)
                Width = Math.Min(BaseWidth * Math.Clamp(_settings.WindowScale, MinScale, MaxScale), work.Width);
            else if (_settings.WindowWidth >= 750)   // 예전 버전(기본 창틀 포함 폭)에서 저장한 설정: 창틀 16만큼 빼서 같은 크기로
                Width = Math.Min(_settings.WindowWidth - 16, work.Width);

            RestoreWindowPosition();
        }

        /// <summary>
        /// 종료 전 위치로 연다. 모니터를 빼는 등으로 저장된 위치가 지금 화면 밖이면(제목 표시줄을 잡을 수 없으면)
        /// 쓰지 않고 윈도우 기본 위치로 둔다.
        /// </summary>
        private void RestoreWindowPosition()
        {
            if (_settings.WindowLeft is not double left || _settings.WindowTop is not double top) return;

            // 창의 제목 표시줄 띠(위쪽 40px)가 어느 화면 영역과 50px 이상 겹쳐야 잡을 수 있는 위치로 본다
            double vx = SystemParameters.VirtualScreenLeft, vy = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth, vh = SystemParameters.VirtualScreenHeight;
            double overlapW = Math.Min(left + Width, vx + vw) - Math.Max(left, vx);
            double overlapH = Math.Min(top + 40, vy + vh) - Math.Max(top, vy);
            if (overlapW < 50 || overlapH < 20) return;

            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        private void SaveWindowSize()
        {
            // 최대화/최소화 상태에서는 창의 "원래 크기"(RestoreBounds)를 저장한다
            var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
            if (bounds.Width >= MinWidth) { _settings.WindowWidth = bounds.Width; _settings.WindowScale = bounds.Width / BaseWidth; }
            _settings.WindowLeft = bounds.Left;
            _settings.WindowTop = bounds.Top;
            // 자동 맞춤(SizeToContent=Height) 상태면 높이는 저장하지 않는다
            _settings.WindowHeight = SizeToContent == SizeToContent.Manual && bounds.Height >= MinHeight ? bounds.Height : 0;
        }

        /// <summary>섹션마다 접힘 상태를 설정 파일에 기억합니다(다음 실행 때도 그대로).</summary>
        private void SetupSections()
        {
            var sections = new (Expander Expander, string Key)[]
            {
                (SecRom, "rom"), (SecCmRom, "cmrom"), (SecChannel, "channel"), (SecMidi, "midi"),
                (SecSc55Rom, "sc55rom"), (SecRecord, "record"), (SecAudio, "audio"), (SecLog, "log"),
            };
            // 설정과 도움말은 이제 별도의 창이다(InitChrome에서 본문을 떼어 창에 넣는다). 아래는 설정 창 안의 섹션 접힘 상태 기억.

            foreach (var (expander, key) in sections)
            {
                expander.IsExpanded = !_settings.CollapsedSections.Contains(key);
                expander.Expanded += (_, _) => { _settings.CollapsedSections.Remove(key); };
                expander.Collapsed += (_, _) =>
                {
                    if (!_settings.CollapsedSections.Contains(key)) _settings.CollapsedSections.Add(key);
                   
                };
            }
        }

        /// <summary>
        /// 창 높이를 내용에 맞춘다: 설정을 접으면 창도 줄고, 펴면 (작업 영역 높이까지) 늘어난다.
        /// SizeToContent는 사용자가 창 크기를 직접 조절하면 풀려 버리므로, 접고 펼 때마다 다시 걸어 준다.
        /// 늘어난 창이 화면 아래로 삐져나가면 위로 끌어올린다.
        /// force=false(기기 탭 전환 등)는 사용자가 정한 높이를 존중하고, force=true(설정 접기/펴기)는 다시 내용에 맞춘다.
        /// </summary>
        private void FitWindowToContent(bool force = false)
        {
            if (!IsLoaded) return;
            // 사용자가 높이를 직접 조절했거나(SizeToContent가 Manual로 바뀜) 저장된 높이를 복원한 상태면, 기기 탭을 바꾼다고 그 높이를
            // 덮어쓰지 않는다. 설정을 접거나 펼 때(force)만 다시 내용에 맞춘다.
            // 창 높이는 언제나 내용(앞판 + 버튼 줄)에 맞춘다. 배율이 폭에서 정해지는 창이라 높이를 따로 정해 두면 장치를 바꿀 때 아래가 비거나 잘린다.
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var workArea = SystemParameters.WorkArea;
                MaxHeight = ComputeMaxHeight(workArea);
                SizeToContent = SizeToContent.Manual;
                SizeToContent = SizeToContent.Height;
                UpdateLayout();
                if (Top + ActualHeight > workArea.Bottom)
                    Top = Math.Max(workArea.Top, workArea.Bottom - ActualHeight);
            }), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        // ---------------------------------------------------------------
        // 설정 <-> UI
        // ---------------------------------------------------------------

        private void ApplySettingsToUi()
        {
            RomSetCombo.SelectedIndex = Math.Clamp(_settings.Mt32RomSetIndex, 0, 1);
            Mt32RomPathBox.Text = _settings.GetMt32Folder();
            Cm32RomPathBox.Text = _settings.Cm32LRomFolder;
            Sc55RomPathBox.Text = _settings.Sc55RomFolder;

            MasterVolumeSlider.Value = _settings.MasterVolume * 100;
            // SPE3 슬라이더 = SPE3L/SPE3 노브 = 마스터 볼륨(SysEx). 예전 설정의 믹서 음량(Mt32Volume)은 곱해서 이어받아 소리 크기가 그대로다.
            int mt32Volume = (int)Math.Round(Math.Clamp(_settings.Mt32Volume * _settings.Mt32MasterVolume, 1, 100));
            Mt32VolumeSlider.Value = mt32Volume;
            Mt32Panel.SetMasterVolume(mt32Volume);
            // CM-32L은 따로 저장한 값이 있으면 그 값, 없으면(예전 설정) MT-32 값을 이어받는다
            int cm32Volume = _settings.Cm32MasterVolume >= 0 ? Math.Clamp(_settings.Cm32MasterVolume, 1, 100) : mt32Volume;
            Cm32VolumeSlider.Value = cm32Volume;
            Cm32Panel.SetMasterVolume(cm32Volume);
            Sc55VolumeSlider.Value = _settings.Sc55Volume * 100;
            AutoStartCheck.IsChecked = _settings.AutoStart;
            RecordMidiCheck.IsChecked = _settings.RecordMidi;
            RecordMp3Check.IsChecked = _settings.RecordMp3;
            RecordModeCombo.SelectedIndex = _settings.RecordPerSong ? 0 : 1;
            RecordFolderBox.Text = RecordFolderOrDefault(_settings.RecordFolder);
            UpdateCheck.IsChecked = _settings.CheckForUpdates;

            LanguageCombo.ItemsSource = new[] { "Auto (Windows language / 윈도 언어)", "한국어", "English" };
            LanguageCombo.SelectedIndex = _settings.Language switch { "ko" => 1, "en" => 2, _ => 0 };

            DefaultEngineCombo.SelectedIndex = RowOfEngineIndex(Math.Clamp(_settings.DefaultEngineIndex, 0, 2));

            SelectComboByName(MidiInCombo, _settings.MidiInDeviceName);

            // 저장된 채널 배정 복원
            foreach (var kv in _settings.ChannelAssignments)
            {
                if (!int.TryParse(kv.Key, out int ch)) continue;
                _router.AssignChannel(ch, EngineByIndex(kv.Value));
            }

            if (_settings.ChannelAssignments.Count > 0)
                Log($"저장된 채널 배정 {_settings.ChannelAssignments.Count}개를 불러왔습니다");

            // MIDI 종류: 저장된 종류가 있으면 시작할 때 그대로 적용, 자동 감지 체크 복원
            AutoKindCheck.IsChecked = _settings.AutoDetectKind;
            var savedKind = (MidiKind)Math.Clamp(_settings.MidiKindIndex, 0, 3);
            _applyingKind = true;
            KindCombo.SelectedIndex = RowOfKind(savedKind);
            _applyingKind = false;
            if (savedKind != MidiKind.Custom)
            {
                _skipTabSwitchOnce = true; // 소리 경로만 복원하고, 화면 탭은 위에서 복원한 마지막 탭 그대로 둔다
                _router.ApplyKind(savedKind, automatic: false);
            }

            // 탭/맵 복원
            _tabs[TabForEngineIndex(Math.Clamp(_settings.ActiveEngineIndex, 0, 2))].IsChecked = true;

            ApplyVolumes();
        }

        private void CaptureUiToSettings()
        {
            _settings.Mt32RomSetIndex = Math.Clamp(RomSetCombo.SelectedIndex, 0, 1);
            SetMt32FolderForCurrentSet(Mt32RomPathBox.Text);
            _settings.Cm32LRomFolder = Cm32RomPathBox.Text;
            _settings.Sc55RomFolder = Sc55RomPathBox.Text;

            _settings.MasterVolume = MasterVolumeSlider.Value / 100.0;
            _settings.Mt32Volume = 1.0;   // 예전의 믹서 음량 칸: 지금은 슬라이더가 마스터 볼륨이라 1로 고정(아래 Mt32MasterVolume에 저장)
            _settings.Mt32MasterVolume = Math.Clamp((int)Math.Round(Mt32VolumeSlider.Value), 0, 100);
            _settings.Cm32MasterVolume = Math.Clamp((int)Math.Round(Cm32VolumeSlider.Value), 0, 100);
            _settings.Sc55Volume = Sc55VolumeSlider.Value / 100.0;
            _settings.AutoStart = AutoStartCheck.IsChecked == true;
            _settings.RecordMidi = RecordMidiCheck.IsChecked == true;
            _settings.RecordMp3 = RecordMp3Check.IsChecked == true;
            _settings.RecordPerSong = RecordModeCombo.SelectedIndex != 1;
            // 기본 폴더 그대로면 빈 값으로 저장한다(사용자 폴더가 바뀌어도 따라가게)
            _settings.RecordFolder = string.Equals(RecordFolderBox.Text.Trim(), RecordFolderOrDefault(""), StringComparison.OrdinalIgnoreCase) ? "" : RecordFolderBox.Text.Trim();
            _settings.CheckForUpdates = UpdateCheck.IsChecked == true;
            _settings.AutoDetectKind = AutoKindCheck.IsChecked == true;
            _settings.Language = LanguageCombo.SelectedIndex switch { 1 => "ko", 2 => "en", _ => "auto" };

            _settings.MidiInDeviceName = MidiInCombo.SelectedItem as string ?? "";
        }

        private void SetMt32FolderForCurrentSet(string path)
        {
            switch (RomSetCombo.SelectedIndex)
            {
                case 1: _settings.Mt32NewRomFolder = path; break;
                default: _settings.Mt32OldRomFolder = path; break;
            }
        }

        private static void SelectComboByName(ComboBox combo, string name)
        {
            if (string.IsNullOrEmpty(name) || combo.ItemsSource is null) return;
            var items = combo.ItemsSource.Cast<object>().Select(o => o?.ToString() ?? "").ToList();
            int i = items.FindIndex(x => x == name);
            if (i >= 0) combo.SelectedIndex = i;
        }

        /// <summary>엔진 목록(채널 배정의 "엔진", 기본 엔진)에 보이는 순서. 값은 저장되는 엔진 번호이고, CM-32L이 맨 위다.</summary>
        private static readonly int[] EngineDisplayOrder = { 2, 0, 1 };

        /// <summary>목록의 몇 번째 줄이 가리키는 엔진 번호(선택이 없으면 첫 줄).</summary>
        private static int EngineIndexAtRow(int row) => EngineDisplayOrder[Math.Clamp(row, 0, EngineDisplayOrder.Length - 1)];

        /// <summary>엔진 번호가 목록의 몇 번째 줄에 있는지.</summary>
        private static int RowOfEngineIndex(int engineIndex) => Math.Max(Array.IndexOf(EngineDisplayOrder, engineIndex), 0);

        private ISynthEngine EngineByIndex(int index) => index switch
        {
            1 => _sc55,
            2 => _cm32,
            _ => _mt32,
        };

        // ---------------------------------------------------------------
        // 탭
        // ---------------------------------------------------------------

        /// <summary>
        /// 탭 3개. 탭은 "화면에 어느 장치를 띄울지"만 고른다. CM-32L과 MT-32는 같은 엔진 코드를 쓰지만 따로 도는 엔진 두 개라서,
        /// 탭을 바꿔도 소리 경로도 ROM도 바뀌지 않는다(예전에는 CM-32L 탭이 MT-32 엔진의 ROM 세트를 바꿨다).
        /// </summary>
        private enum DeviceTab { Cm32L, Mt32, Sc55 }

        private readonly System.Collections.Generic.Dictionary<DeviceTab, RadioButton> _tabs = new();
        private bool _restoringRomSet;   // 새 ROM 세트를 못 열어 목록을 되돌리는 중(되돌리는 변경을 다시 적용하지 않는다)

        private static DeviceTab TabForEngineIndex(int engineIndex) => engineIndex switch
        {
            1 => DeviceTab.Sc55,
            2 => DeviceTab.Cm32L,
            _ => DeviceTab.Mt32,
        };

        private static int EngineIndexOfTab(DeviceTab device) => device switch
        {
            DeviceTab.Sc55 => 1,
            DeviceTab.Cm32L => 2,
            _ => 0,
        };

        private static int RomSetIndexOf(Mt32RomSet set) => set == Mt32RomSet.Mt32New ? 1 : 0;

        private void BuildEngineTabs()
        {
            var first = TabForEngineIndex(Math.Clamp(_settings.ActiveEngineIndex, 0, 2));
            AddEngineTab("SPE3L", DeviceTab.Cm32L, first);
            AddEngineTab("SPE3", DeviceTab.Mt32, first);
            AddEngineTab("SPE5", DeviceTab.Sc55, first);
        }

        private void AddEngineTab(string label, DeviceTab device, DeviceTab initial)
        {
            var tab = new RadioButton
            {
                Content = label,
                GroupName = "EngineTab",
                Style = (Style)FindResource("EngineTab"),
                IsChecked = device == initial,
            };
            tab.Checked += (_, _) => ShowDevice(device);
            EngineTabGrid.Children.Add(tab);
            _tabs[device] = tab;
            if (device == initial) ShowDevice(device);
        }

        /// <summary>
        /// 탭은 "화면에 어느 장치를 띄울지"만 바꿉니다. 소리 경로(라우터)는 절대
        /// 건드리지 않습니다.
        ///
        /// 예전에는 탭을 바꾸면 _router.ActiveEngine도 같이 바뀌었는데, 그러면
        /// SC-88Pro 탭을 누르는 순간 배정 안 된 모든 채널이 "외부 전달" 엔진으로
        /// 넘어갑니다. 그 전달 대상이 입력으로 쓰는 loopMIDI 포트와 같으면
        /// 들어온 MIDI가 같은 포트로 되돌아가 무한 루프가 됩니다. 화면 전환이
        /// 소리 경로를 바꾸는 것 자체가 예상 밖의 동작이라 분리했습니다.
        /// </summary>
        private void ShowDevice(DeviceTab device)
        {
            Cm32Panel.Visibility = device == DeviceTab.Cm32L ? Visibility.Visible : Visibility.Collapsed;
            Mt32Panel.Visibility = device == DeviceTab.Mt32 ? Visibility.Visible : Visibility.Collapsed;
            Sc55Panel.Visibility = device == DeviceTab.Sc55 ? Visibility.Visible : Visibility.Collapsed;

            // 장치별 전용 설정 카드도 같이 전환합니다.
            RomSetCard.Visibility = device == DeviceTab.Mt32 ? Visibility.Visible : Visibility.Collapsed;
            CmRomCard.Visibility = device == DeviceTab.Cm32L ? Visibility.Visible : Visibility.Collapsed;
            FitWindowToContent();
            Sc55RomCard.Visibility = device == DeviceTab.Sc55 ? Visibility.Visible : Visibility.Collapsed;

            if (_uiReady)
                _settings.ActiveEngineIndex = EngineIndexOfTab(device);
        }

        // ---------------------------------------------------------------
        // 이벤트 핸들러
        // ---------------------------------------------------------------

        private void PopulateDevices()
        {
            try
            {
                MidiInCombo.ItemsSource = RawMidiIn.ListDevices();
            }
            catch (Exception ex)
            {
                Log($"MIDI 장치 목록 조회 실패: {ex.Message}");
            }
        }

        private void OnRomSetChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_uiReady) return;
            int index = Math.Clamp(RomSetCombo.SelectedIndex, 0, 1);
            _settings.Mt32RomSetIndex = index;
            _settings.Mt32LastMtRomSetIndex = index;
            Mt32RomPathBox.Text = _settings.GetMt32Folder();

            // 이미 시작된 엔진이면 바로 새 세트로 바꾼다(시작 전이면 시작 버튼이 반영한다). CM-32L 엔진은 건드리지 않는다.
            if (!_restoringRomSet && _mt32.IsOpen) ApplyRomSetToOpenEngine();
        }

        /// <summary>
        /// 열려 있는 MT-32 엔진을 목록에서 고른 ROM 세트로 다시 연다(StartMt32가 재생 중인 곡/게임의 설정도 새 엔진에 이어 준다).
        /// 새 세트를 못 열었으면(ROM 폴더가 비었거나 파일이 없음) 엔진은 이전 세트 그대로이므로, 목록도 그 세트로 되돌린다.
        /// 목록의 변경 이벤트 안에서 부르므로 이 호출이 마지막 일이어야 한다.
        /// </summary>
        private async void ApplyRomSetToOpenEngine()
        {
            int wanted = RomSetCombo.SelectedIndex;
            await StartMt32();
            if (!_mt32.IsOpen) return;
            int actual = RomSetIndexOf(_mt32.RomSet);
            if (actual == wanted) return;

            string[] names = { Loc.T("구형 MT-32"), Loc.T("신형 MT-32") };
            Log(string.Format(Loc.T("{0}(으)로 바꾸지 못했습니다 - 위 메시지를 확인하세요. {1}을(를) 그대로 씁니다"),
                names[Math.Clamp(wanted, 0, 1)], names[Math.Clamp(actual, 0, 1)]));
            _restoringRomSet = true;
            try { RomSetCombo.SelectedIndex = actual; }
            finally { _restoringRomSet = false; }
        }

        private void OnBrowseMt32Rom(object sender, RoutedEventArgs e)
        {
            var path = PickFolder(Loc.T("MT-32 ROM 폴더를 고르세요"), Mt32RomPathBox.Text);
            if (path is null) return;
            Mt32RomPathBox.Text = path;
            SetMt32FolderForCurrentSet(path);
        }

        private void OnBrowseCm32Rom(object sender, RoutedEventArgs e)
        {
            var path = PickFolder(Loc.T("CM-32L ROM 폴더를 고르세요"), Cm32RomPathBox.Text);
            if (path is null) return;
            Cm32RomPathBox.Text = path;
            _settings.Cm32LRomFolder = path;
        }

        // ---------------------------------------------------------------
        // 녹음
        // ---------------------------------------------------------------

        private static string L(string s) => Loc.T(s);

        private static string RecordFolderOrDefault(string folder) =>
            string.IsNullOrWhiteSpace(folder)
                ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "SPWare WindSound")
                : folder;

        private void OnRecordToggle(object sender, RoutedEventArgs e)
        {
            if (_recorder.IsOn)
            {
                _recorder.Stop();
                Log("녹음 정지");
                UpdateRecordUi();
                return;
            }
            bool midi = RecordMidiCheck.IsChecked == true, mp3 = RecordMp3Check.IsChecked == true;
            if (!midi && !mp3)
            {
                Log("녹음: 저장할 형식(MIDI 파일 / MP3)을 설정의 녹음에서 하나 이상 고르세요");
                return;
            }
            string folder = RecordFolderOrDefault(RecordFolderBox.Text.Trim());
            try { Directory.CreateDirectory(folder); }
            catch (Exception ex) { Log($"녹음: 저장 폴더를 만들 수 없습니다: {ex.Message}"); return; }

            bool perSong = RecordModeCombo.SelectedIndex != 1;
            _recorder.Start(new Recording.SongRecorder.Options
            {
                SaveMidi = midi,
                SaveMp3 = mp3,
                PerSong = perSong,
                Folder = folder,
                SampleRate = _mixer.WaveFormat.SampleRate,
            });
            Log(perSong ? "녹음 시작 (곡 단위 자동 저장): 곡이 시작되면 녹음합니다" : "녹음 시작 (수동): 정지를 누를 때까지 녹음합니다");
            UpdateRecordUi();
        }

        private string _recordUiText = "";
        private bool _recordUiOn;

        /// <summary>녹음 버튼과 그 옆의 상태 글을 지금 상태에 맞춘다(주기 타이머가 부른다. 바뀐 때만 화면을 건드린다).</summary>
        private void UpdateRecordUi()
        {
            var phase = _recorder.CurrentPhase;
            bool on = phase != Recording.SongRecorder.Phase.Off;
            string text = phase switch
            {
                Recording.SongRecorder.Phase.Armed => L("곡을 기다리는 중"),
                Recording.SongRecorder.Phase.Recording => string.Format(L("녹음 중 {0}"), _recorder.TakeElapsed.ToString(@"m\:ss")),
                Recording.SongRecorder.Phase.Holding => L("반복되는 곡을 저장함 - 다음 곡을 기다리는 중"),
                _ => "",
            };
            if (_recorder.IsSaving) text = text.Length > 0 ? text + " · " + L("저장 중...") : L("저장 중...");
            else if (_recorder.SavedCount > 0) text = (text.Length > 0 ? text + " · " : "") + string.Format(L("저장 {0}개"), _recorder.SavedCount);
            if (text != _recordUiText) { _recordUiText = text; RecordStatusText.Text = text; }
            if (on != _recordUiOn)
            {
                _recordUiOn = on;
                RecordButton.Content = on ? L("■ 정지") : L("● 녹음");
                RecordButton.Background = new System.Windows.Media.SolidColorBrush(on
                    ? System.Windows.Media.Color.FromRgb(0x8E, 0x25, 0x20)
                    : System.Windows.Media.Color.FromRgb(0x30, 0x30, 0x36));
                RecordButton.BorderBrush = new System.Windows.Media.SolidColorBrush(on
                    ? System.Windows.Media.Color.FromRgb(0xC2, 0x4A, 0x42)
                    : System.Windows.Media.Color.FromRgb(0x46, 0x46, 0x4E));
            }
        }

        private void OnBrowseRecordFolder(object sender, RoutedEventArgs e)
        {
            var path = PickFolder(L("녹음 파일을 저장할 폴더를 고르세요"), RecordFolderBox.Text);
            if (path is null) return;
            RecordFolderBox.Text = path;
        }

        private void OnOpenRecordFolder(object sender, RoutedEventArgs e)
        {
            string folder = RecordFolderOrDefault(RecordFolderBox.Text.Trim());
            try
            {
                Directory.CreateDirectory(folder);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", "\"" + folder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex) { Log($"폴더를 열 수 없습니다: {ex.Message}"); }
        }

        private void OnBrowseSc55Rom(object sender, RoutedEventArgs e)
        {
            var path = PickFolder(Loc.T("SC-55mkII ROM 폴더를 고르세요"), Sc55RomPathBox.Text);
            if (path is null) return;
            Sc55RomPathBox.Text = path;
            _settings.Sc55RomFolder = path;
        }

        /// <summary>
        /// .NET 8 WPF에 기본 포함된 OpenFolderDialog를 씁니다
        /// (예전 WinForms FolderBrowserDialog를 끌어올 필요가 없습니다).
        /// </summary>
        private static string? PickFolder(string title, string initial)
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = title };
            if (!string.IsNullOrWhiteSpace(initial) && Directory.Exists(initial))
                dlg.InitialDirectory = initial;
            return dlg.ShowDialog() == true ? dlg.FolderName : null;
        }

        private bool _syncingMt32Volume, _syncingCm32Volume;   // 노브가 슬라이더를 움직이는 동안, 그 변경이 다시 엔진으로 가지 않게

        private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_uiReady) return;
            ApplyVolumes();
            // SPE3 / SPE3L 슬라이더를 움직이면 그 장치의 마스터 볼륨(SysEx)과 패널의 노브가 따라간다
            if (ReferenceEquals(sender, Mt32VolumeSlider) && !_syncingMt32Volume)
            {
                int v = Math.Clamp((int)Math.Round(Mt32VolumeSlider.Value), 0, 100);
                _mt32.SetMasterVolume(v);
                Mt32Panel.SetMasterVolume(v);
            }
            else if (ReferenceEquals(sender, Cm32VolumeSlider) && !_syncingCm32Volume)
            {
                int v = Math.Clamp((int)Math.Round(Cm32VolumeSlider.Value), 0, 100);
                _cm32.SetMasterVolume(v);
                Cm32Panel.SetMasterVolume(v);
            }
        }

        /// <summary>노브(또는 게임이 보낸 볼륨)가 바뀌었을 때 설정의 SPE3 슬라이더를 같은 값으로 옮긴다.</summary>
        private void ShowMt32VolumeInSlider(int volume)
        {
            if (Math.Abs(Mt32VolumeSlider.Value - volume) < 0.5) return;
            _syncingMt32Volume = true;
            try { Mt32VolumeSlider.Value = volume; }
            finally { _syncingMt32Volume = false; }
        }

        /// <summary>CM-32L 노브(또는 게임이 보낸 볼륨)가 바뀌었을 때 설정의 CM-32L 슬라이더를 같은 값으로 옮긴다.</summary>
        private void ShowCm32VolumeInSlider(int volume)
        {
            if (Math.Abs(Cm32VolumeSlider.Value - volume) < 0.5) return;
            _syncingCm32Volume = true;
            try { Cm32VolumeSlider.Value = volume; }
            finally { _syncingCm32Volume = false; }
        }

        private void ApplyVolumes()
        {
            _mixer.MasterVolume = (float)(MasterVolumeSlider.Value / 100.0);
            _mixer.SetEngineVolume(_mt32, 1f);   // SPE3/SPE3L 음량은 슬라이더 = 노브 = 마스터 볼륨(SysEx)이 맡는다: 믹서에서 또 줄이면 두 번 줄어든다
            _mixer.SetEngineVolume(_cm32, 1f);
            _mixer.SetEngineVolume(_sc55, (float)(Sc55VolumeSlider.Value / 100.0));

            MasterVolumeText.Text = ((int)MasterVolumeSlider.Value).ToString();
            Mt32VolumeText.Text = ((int)Mt32VolumeSlider.Value).ToString();
            Cm32VolumeText.Text = ((int)Cm32VolumeSlider.Value).ToString();
            Sc55VolumeText.Text = ((int)Sc55VolumeSlider.Value).ToString();
            Sc55Panel.SetVolumeKnob(Sc55VolumeSlider.Value / 100.0);
        }

        private void OnAssignChannel(object sender, RoutedEventArgs e)
        {
            if (ChannelCombo.SelectedItem is not int channel) return;
            int engineIndex = EngineIndexAtRow(EngineCombo.SelectedIndex);
            var engine = EngineByIndex(engineIndex);
            _router.AssignChannel(channel, engine);
            _settings.SetChannelAssignment(channel, engineIndex);
            Log($"채널 {channel} → {engine.Name} 배정");
            MarkCustomFromUi();
        }

        // ---------------------------------------------------------------
        // MIDI 종류(프리셋) + 자동 감지
        // ---------------------------------------------------------------

        private static int EngineIndexOf(MidiKind kind) => kind switch
        {
            MidiKind.Mt32 => 0,
            MidiKind.GmGs => 1,
            MidiKind.Cm32 => 2,
            _ => -1,
        };

        /// <summary>MIDI 종류 목록에 보이는 순서(값은 MidiKind 숫자). 직접 설정이 맨 위, 그 아래로 CM-32L, MT-32, GM·GS 순.</summary>
        private static readonly int[] KindDisplayOrder = { 0, 3, 1, 2 };

        private static MidiKind KindAtRow(int row) => (MidiKind)KindDisplayOrder[Math.Clamp(row, 0, KindDisplayOrder.Length - 1)];

        private static int RowOfKind(MidiKind kind) => Math.Max(Array.IndexOf(KindDisplayOrder, (int)kind), 0);

        /// <summary>콤보에서 종류를 골랐을 때: 직접 설정이면 그대로 두고, 아니면 배정과 기본 엔진을 그 종류로 바꾼다.</summary>
        private void OnKindComboChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_applyingKind || !_uiReady) return;
            var kind = KindAtRow(KindCombo.SelectedIndex);
            if (kind == MidiKind.Custom)
            {
                _router.MarkCustom();
                _settings.MidiKindIndex = 0;
                Log("MIDI 종류: 직접 설정 (채널 배정과 기본 엔진을 직접 관리합니다)");
                return;
            }
            _router.ApplyKind(kind, automatic: false);
        }

        /// <summary>종류가 적용됐을 때(콤보 선택 또는 자동 감지) 화면과 설정을 맞춘다. UI 스레드에서 호출.</summary>
        private void OnKindChanged(MidiKind kind, bool automatic)
        {
            _applyingKind = true;
            try
            {
                KindCombo.SelectedIndex = RowOfKind(kind);
                int engineIndex = EngineIndexOf(kind);
                if (engineIndex >= 0)
                {
                    DefaultEngineCombo.SelectedIndex = RowOfEngineIndex(engineIndex);
                    // 보이는 기기도 그 종류에 맞춰 준다 (소리 경로와는 무관한 화면 전환).
                    // 단, 시작할 때 저장된 종류를 복원하는 첫 변경은 건너뛴다: 사용자가 마지막으로 보던 탭이 우선이다.
                    if (_skipTabSwitchOnce)
                    {
                        _skipTabSwitchOnce = false;
                    }
                    else
                    {
                        _tabs[TabForEngineIndex(engineIndex)].IsChecked = true;
                    }
                }
                _settings.MidiKindIndex = (int)kind;
                _settings.ChannelAssignments.Clear();
            }
            finally
            {
                _applyingKind = false;
            }

            string name = MidiKindDetector.Describe(kind);
            Log(automatic
                ? $"MIDI 종류 자동 감지: {name} → 채널 배정을 자동으로 바꿨습니다"
                : $"MIDI 종류 '{name}' 적용 (개별 채널 배정 해제, 기본 엔진 변경)");
        }

        /// <summary>사용자가 채널 배정/기본 엔진을 손으로 바꿨을 때: 종류를 '직접 설정'으로 돌린다.</summary>
        private void MarkCustomFromUi()
        {
            _router.MarkCustom();
            _settings.MidiKindIndex = 0;
            if (KindCombo.SelectedIndex != 0)
            {
                _applyingKind = true;
                KindCombo.SelectedIndex = 0;
                _applyingKind = false;
            }
        }

        /// <summary>
        /// SPE3L 패널의 전원 스위치. 끄면 SPE3L 엔진만 닫아서(SPE3 엔진은 그대로 켜져 있다) 소리도 MIDI 램프도 멈추고,
        /// 켜면 CM-32L ROM으로 다시 연다(재생 중이던 곡 설정은 이어받는다). 시작 버튼도 같은 방식으로 켠다.
        /// </summary>
        private bool _coldBootNext;     // SPE3: 끈 뒤 처음 켜는 것은 실기처럼 처음 상태로 시작한다(곡 설정을 이어받지 않는다)
        private bool _cmColdBootNext;   // SPE3L: 스위치로 끈 뒤 처음 켜는 것

        private async void OnCm32PowerToggle(bool on)
        {
            if (on)
            {
                if (!_starting) await StartCm32();   // 전체 시작 중이면 그 안에서 켜진다
            }
            else if (_cm32.IsOpen)
            {
                _cm32.Dispose();
                _cmColdBootNext = true;
                Log("SPE3L 전원을 껐습니다 (다시 켜려면 전원 스위치나 시작 버튼)");
            }
            Cm32Panel.SetPowered(_cm32.IsOpen);
        }

        private void OnStart(object sender, RoutedEventArgs e) => _ = StartAllAsync();

        // ------------------------------------------------------------------
        // 엔진 켜기: 화면이 멈추지 않게, 오래 걸리는 Open()만 백그라운드 스레드에서 하고 나머지(설정 읽기, 곡 설정 이어받기, 로그, 패널)는 화면 스레드에서 한다.
        // (예전에는 시작 한 번에 엔진 여러 개를 화면 스레드에서 열어 몇 초 동안 창이 멈췄다.)
        // ------------------------------------------------------------------

        private bool _starting;
        private System.Threading.Tasks.Task _startAllTask = System.Threading.Tasks.Task.CompletedTask;
        private readonly System.Collections.Generic.List<System.Threading.Tasks.Task> _openTasks = new();

        /// <summary>엔진을 켠다. 이미 켜는 중이면 새로 시작하지 않고 그 작업을 돌려준다(끝나면 완료).</summary>
        private System.Threading.Tasks.Task StartAllAsync()
        {
            if (_starting) return _startAllTask;
            _starting = true;
            _startAllTask = RunStartAll();
            return _startAllTask;
        }

        private async System.Threading.Tasks.Task RunStartAll()
        {
            try
            {
                CaptureUiToSettings();

                // 각 구성요소를 독립적으로 시도 - 하나가 실패해도 나머지는 계속 진행됩니다.
                await StartMt32();
                await StartCm32();
                await StartSc55();
                if (_cleanedUp) return;
                StartAudio();
                StartMidiInput();
            }
            catch (Exception ex)
            {
                if (!_cleanedUp) Log(string.Format(Loc.T("시작 중 오류: {0}"), ex.Message));
            }
            finally
            {
                _starting = false;
            }
        }

        /// <summary>엔진의 Open()을 백그라운드 스레드에서 한다. 종료할 때 끝날 때까지 기다릴 수 있게 기억해 둔다.</summary>
        private System.Threading.Tasks.Task RunOpen(Action open)
        {
            var task = System.Threading.Tasks.Task.Run(open);
            lock (_openTasks)
            {
                _openTasks.RemoveAll(t => t.IsCompleted);
                _openTasks.Add(task);
            }
            return task;
        }

        /// <summary>열리는 중인 엔진이 있으면 끝날 때까지 기다린다(열리는 도중에 닫으면 네이티브 쪽이 망가진다). 종료 단계에서 쓴다.</summary>
        private void WaitOpenTasks()
        {
            System.Threading.Tasks.Task[] tasks;
            lock (_openTasks) tasks = _openTasks.ToArray();
            try { System.Threading.Tasks.Task.WaitAll(tasks, 20000); } catch { /* 열기 실패는 이미 로그에 남았다 */ }
        }

        /// <summary>지금 이 엔진이 MIDI를 받고 있는가(기본 엔진이거나 MIDI 종류가 이 엔진의 것).</summary>
        private bool IsRoutedTo(ISynthEngine engine, MidiKind kind) =>
            ReferenceEquals(_router.ActiveEngine, engine) || _router.CurrentKind == kind;

        private System.Threading.Tasks.Task StartMt32() => StartMt32Family(cm: false);
        private System.Threading.Tasks.Task StartCm32() => StartMt32Family(cm: true);

        /// <summary>SPE3 엔진(cm=false) 또는 SPE3L 엔진(cm=true)을 ROM으로 연다. 두 엔진은 서로 따로 열고 닫는다.</summary>
        private async System.Threading.Tasks.Task StartMt32Family(bool cm)
        {
            var engine = cm ? _cm32 : _mt32;
            try
            {
                string folder = cm ? Cm32RomPathBox.Text : Mt32RomPathBox.Text;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    Log(cm ? "SPE3L 건너뜀: ROM 폴더가 지정되지 않았습니다 (모듈 메뉴에서 SPE3L을 고른 뒤 설정에서 ROM 폴더를 고르세요)"
                           : "SPE3 건너뜀: MT-32 ROM 폴더가 지정되지 않았습니다 (모듈 메뉴에서 SPE3을 고른 뒤 설정의 ROM 세트에서 폴더를 고르세요)");
                    return;
                }

                var romSet = cm ? Mt32RomSet.Cm32L : RomSetCombo.SelectedIndex == 1 ? Mt32RomSet.Mt32New : Mt32RomSet.Mt32Old;

                // 파일명이 표준과 다를 수 있으니 폴더 안에서 찾아냅니다.
                string? control = FindRom(folder, cm ? "CM32L_CONTROL" : "MT32_CONTROL", "CONTROL");
                string? pcm = FindRom(folder, cm ? "CM32L_PCM" : "MT32_PCM", "PCM");

                if (control is null || pcm is null)
                {
                    string missing = control is null && pcm is null ? "CONTROL과 PCM 둘 다"
                                   : control is null ? "CONTROL" : "PCM";
                    Log(cm ? $"SPE3L 건너뜀: CM-32L {missing} ROM을 찾지 못했습니다. 지정한 폴더: {folder}"
                           : $"SPE3 건너뜀: MT-32 {missing} ROM을 찾지 못했습니다. 지정한 폴더: {folder}");
                    LogFolderContents(folder);
                    return;
                }

                // 시작 버튼을 다시 눌렀는데 ROM 세트도 폴더도 그대로면 건드리지 않는다(다시 열면 게임이 보낸 설정이 사라진다).
                bool reopen = engine.IsOpen;
                if (reopen && engine.RomSet == romSet &&
                    string.Equals(engine.ControlRomPath, control, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(engine.PcmRomPath, pcm, StringComparison.OrdinalIgnoreCase))
                {
                    Log(cm ? $"SPE3L: ROM 세트({romSet})가 그대로라서 다시 열지 않습니다"
                           : $"SPE3: ROM 세트({romSet})가 그대로라서 다시 열지 않습니다");
                    return;
                }

                Log(cm ? $"CM-32L ROM 발견 - CONTROL: {Path.GetFileName(control)}, PCM: {Path.GetFileName(pcm)}"
                       : $"MT-32 ROM 발견 - CONTROL: {Path.GetFileName(control)}, PCM: {Path.GetFileName(pcm)}");

                var (prevSet, prevControl, prevPcm) = (engine.RomSet, engine.ControlRomPath, engine.PcmRomPath);
                engine.RomSet = romSet;
                engine.ControlRomPath = control;
                engine.PcmRomPath = pcm;
                try { await RunOpen(() => engine.Open()); }
                catch
                {
                    // 새 ROM을 못 열었으면 이전 인스턴스가 그대로 살아 있다: 설정값도 되돌려야 다음 시작 때 "그대로"로 오해하지 않는다.
                    (engine.RomSet, engine.ControlRomPath, engine.PcmRomPath) = (prevSet, prevControl, prevPcm);
                    throw;
                }
                if (_cleanedUp) return;   // 여는 동안 앱이 종료됐다
                bool coldBoot = cm ? _cmColdBootNext : _coldBootNext;
                if (cm) _cmColdBootNext = false; else _coldBootNext = false;
                if (coldBoot) Log(cm ? "SPE3L 전원을 켰습니다 - 처음 상태에서 시작합니다 (재생 중이던 곡 설정은 이어받지 않습니다)"
                                     : "SPE3 전원을 켰습니다 - 처음 상태에서 시작합니다 (재생 중이던 곡 설정은 이어받지 않습니다)");
                else if (_router.RestoreTo(engine)) Log(cm ? "이전에 재생 중이던 곡 설정을 이어받았습니다 (SPE3L)"
                                                           : "이전에 재생 중이던 곡 설정을 이어받았습니다 (SPE3)");
                // 엔진이 열린 뒤, 지금 이 엔진으로 MIDI가 가고 있으면 연주 중인 곡/게임이 보낸 설정(SysEx, 음색, 음량)과 눌린 음을 새 엔진에 보낸다.
                // 켜진 채로 다시 연 경우뿐 아니라, 게임이 먼저 연주 중일 때 처음 여는 경우도 해당한다(안 보내면 소리가 비거나 다른 음색으로 난다).
                else if (IsRoutedTo(engine, cm ? MidiKind.Cm32 : MidiKind.Mt32) && _router.ReplayStateTo(engine))
                    Log(cm ? "SPE3L: 지금 재생 중이던 설정을 이어받았습니다" : "SPE3: 지금 재생 중이던 설정을 이어받았습니다");
                if (!cm && (reopen || coldBoot)) Mt32Panel.ForgetPartState();   // 새 인스턴스는 파트 음량이 모두 100: 패널이 기억하던 파트 음량/선택도 처음으로
                var slider = cm ? Cm32VolumeSlider : Mt32VolumeSlider;
                int volume = Math.Clamp((int)Math.Round(slider.Value), 0, 100);   // 슬라이더 = 노브(지난번 위치를 불러왔거나 지금 위치)
                engine.SetMasterVolume(volume);   // 액정 Vol도 따라 바뀐다
                if (cm) Cm32Panel.SetMasterVolume(volume); else Mt32Panel.SetMasterVolume(volume);
                Log(cm ? $"SPE3L 엔진 초기화 완료 ({engine.RomSet}) - {Mt32Engine.GetLastNativeMessage()}"
                       : $"SPE3 엔진 초기화 완료 ({engine.RomSet}) - {Mt32Engine.GetLastNativeMessage()}");
                Log("  └ 참고: 실기는 기본 상태에서 MIDI 채널 1번(0-based 0)에 파트가 " +
                    "배정되어 있지 않습니다. 채널 2번 이상으로 테스트해보세요.");
            }
            catch (DllNotFoundException)
            {
                Log((cm ? "SPE3L" : "SPE3") + " 초기화 실패: mt32_wrap.dll을 찾을 수 없습니다. " +
                    @"직접 빌드한 DLL을 exe와 같은 폴더(또는 Native\x64\)에 넣어주세요.");
            }
            catch (Exception ex)
            {
                Log(cm ? $"SPE3L 초기화 실패: {ex.Message}" : $"SPE3 초기화 실패: {ex.Message}");
            }
        }

        /// <summary>
        /// 예전에는 SPE3L이 SPE3 엔진에 올리는 ROM 세트의 하나였다(Mt32RomSetIndex == 2, 탭이 그 목록과 한 몸).
        /// 지금은 따로 도는 엔진(엔진 번호 2)이라서, 그 상태로 끝낸 설정을 새 구조로 옮겨 같은 소리로 시작하게 한다.
        /// </summary>
        private void MigrateOldCm32Settings()
        {
            if (_settings.Mt32RomSetIndex != 2) return;
            _settings.Mt32RomSetIndex = Math.Clamp(_settings.Mt32LastMtRomSetIndex, 0, 1);
            if (_settings.MidiKindIndex == 1) _settings.MidiKindIndex = (int)MidiKind.Cm32;   // MT-32 종류였으면 CM-32L 종류로
            if (_settings.DefaultEngineIndex == 0) _settings.DefaultEngineIndex = 2;
            if (_settings.ActiveEngineIndex == 0) _settings.ActiveEngineIndex = 2;
            foreach (var key in _settings.ChannelAssignments.Keys.ToList())
                if (_settings.ChannelAssignments[key] == 0) _settings.ChannelAssignments[key] = 2;
        }

        /// <summary>
        /// 폴더에서 ROM 파일을 찾습니다. 세 단계로 시도합니다.
        ///  1) 폴더 바로 아래에 표준 이름(MT32_CONTROL.ROM 등)이 있는지
        ///  2) 폴더 바로 아래에 키워드(CONTROL/PCM)가 들어간 파일이 있는지
        ///     - 덤프 파일명이 "MT32_CONTROL_1987-10-07_v1_07.ROM"처럼 길 수 있으므로
        ///  3) 하위 폴더까지 뒤져서 키워드 매칭
        ///     - 사용자가 MT32-old의 상위 폴더(Roms)를 골랐을 수도 있으므로
        /// </summary>
        private static string? FindRom(string folder, string exactStem, string keyword)
        {
            try
            {
                string exact = Path.Combine(folder, exactStem + ".ROM");
                if (File.Exists(exact)) return exact;

                var top = Directory.EnumerateFiles(folder)
                    .FirstOrDefault(f => Path.GetFileName(f).Contains(keyword, StringComparison.OrdinalIgnoreCase));
                if (top is not null) return top;

                return Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .FirstOrDefault(f => Path.GetFileName(f).Contains(keyword, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// SC-55mkII ROM 5개의 실제 크기를 표준값과 대조해서 로그에 남깁니다.
        /// 표준: rom1=32KB, rom2=512KB, rom_sm=4KB, waverom1=2MB, waverom2=1MB
        /// </summary>
        private void LogSc55RomSizes(string folder)
        {
            var expected = new (string Name, long Size)[]
            {
                ("rom1.bin", 32768),
                ("rom2.bin", 524288),
                ("rom_sm.bin", 4096),
                ("waverom1.bin", 2097152),
                ("waverom2.bin", 1048576),
            };

            foreach (var (name, size) in expected)
            {
                string path = Path.Combine(folder, name);
                if (!File.Exists(path))
                {
                    Log($"  └ {name}: 없음 (!)");
                    continue;
                }
                long actual = new FileInfo(path).Length;
                string mark = actual == size ? "OK" : $"크기 불일치! 표준 {size:N0}바이트";
                Log($"  └ {name}: {actual:N0}바이트 - {mark}");
            }
        }

        /// <summary>
        /// ROM을 못 찾았을 때, 그 폴더에 실제로 어떤 파일이 있는지 로그로 보여줍니다.
        /// 경로는 맞는데 파일이 없는 건지, 엉뚱한 폴더를 고른 건지 바로 알 수 있습니다.
        /// </summary>
        private void LogFolderContents(string folder)
        {
            try
            {
                var files = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                    .Take(20)
                    .Select(f => Path.GetRelativePath(folder, f))
                    .ToList();

                if (files.Count == 0)
                {
                    Log($"  └ 그 폴더는 비어 있습니다: {folder}");
                    return;
                }

                Log($"  └ 그 폴더에 있는 파일: {string.Join(", ", files)}");
            }
            catch (Exception ex)
            {
                Log($"  └ 폴더를 읽지 못했습니다: {ex.Message}");
            }
        }

        private async System.Threading.Tasks.Task StartSc55()
        {
            try
            {
                string folder = Sc55RomPathBox.Text;
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
                {
                    Log("SPE5 건너뜀: SC-55mkII ROM 폴더가 지정되지 않았습니다 (모듈 메뉴에서 SPE5를 고른 뒤 설정에서 폴더를 고르세요)");
                    return;
                }

                // 시작 버튼을 다시 눌렀는데 폴더가 그대로면 건드리지 않는다(다시 부팅하면 몇 초 멈추고 곡이 보낸 설정이 사라진다).
                bool reopen = _sc55.IsOpen;
                if (reopen && string.Equals(_sc55.RomDirectory, folder, StringComparison.OrdinalIgnoreCase))
                {
                    Log("SPE5: 이미 켜져 있어서 다시 부팅하지 않습니다");
                    return;
                }

                // 시작 전에 파일 5개의 크기를 찍어둡니다. 크기가 0이거나 표준과
                // 다르면 그 자체로 원인이 드러납니다(덤프 손상, 다른 기종 등).
                LogSc55RomSizes(folder);
                Log("  └ SPE5 펌웨어 부팅 중... (몇 초 걸립니다)");

                string prevDir55 = _sc55.RomDirectory;
                _sc55.RomDirectory = folder;
                try { await RunOpen(() => _sc55.Open()); }
                catch { _sc55.RomDirectory = prevDir55; throw; }   // 못 열었으면(이전 인스턴스가 남은 경우) 다음 시작 때 "그대로"로 오해하지 않게 되돌린다
                if (_cleanedUp) return;
                if (_router.RestoreTo(_sc55)) Log("이전에 재생 중이던 곡 설정을 이어받았습니다 (SPE5)");
                // 엔진이 열린 뒤, 지금 이 엔진으로 MIDI가 가고 있으면 연주 중인 곡/게임이 보낸 설정(SysEx, 음색, 음량)과 눌린 음을 새 엔진에 보낸다.
                // 켜진 채로 다시 연 경우뿐 아니라, 게임이 먼저 연주 중일 때 처음 여는 경우도 해당한다(안 보내면 소리가 비거나 다른 음색으로 난다).
                else if (IsRoutedTo(_sc55, MidiKind.GmGs) && _router.ReplayStateTo(_sc55))
                    Log("SPE5: 지금 재생 중이던 설정을 이어받았습니다");
                Log($"SPE5 엔진 초기화 완료 - {Sc55Engine.GetLastNativeMessage()}");
                if (_settings.Sc55LcdContrast is >= 1 and <= 16)
                {
                    _sc55.SetLcdContrast(_settings.Sc55LcdContrast); // 지난번에 맞춰 둔 LCD 대비 복원
                    Log($"  └ SPE5 LCD 대비 {_settings.Sc55LcdContrast} 복원");
                }
            }
            catch (DllNotFoundException)
            {
                Log("SPE5 초기화 실패: nuked_sc55_wrap.dll을 찾을 수 없습니다. " +
                    "빌드한 DLL을 exe와 같은 폴더(또는 Native\\x64\\)에 넣어주세요.");
            }
            catch (Exception ex)
            {
                Log($"SPE5 초기화 실패: {ex.Message}");
                LogFolderContents(Sc55RomPathBox.Text);
            }
        }

        private void StartAudio()
        {
            try
            {
                if (_audioOutput is null)
                {
                    // 현재 기본 재생 장치 이름을 로그에 남긴다. 신호는 오는데 소리만 안 나는 증상(다른 프로그램이
                    // 먼저 그 장치를 한 번 연 뒤에야 정상화되는 경우가 있었다 - 원인은 Windows/드라이버 쪽으로 보이며
                    // 이 앱 안에서 재현/확정은 못 했다)이 다시 생기면, 이 로그로 어느 장치였는지 비교할 수 있다.
                    try
                    {
                        using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                        using var device = enumerator.GetDefaultAudioEndpoint(
                            NAudio.CoreAudioApi.DataFlow.Render, NAudio.CoreAudioApi.Role.Multimedia);
                        Log($"  └ 기본 재생 장치: {device.FriendlyName}");
                    }
                    catch (Exception devEx)
                    {
                        Log($"  └ 기본 재생 장치를 확인하지 못했습니다: {devEx.Message}");
                    }

                    _audioOutput = new WasapiOut(NAudio.CoreAudioApi.AudioClientShareMode.Shared, 30);
                    _audioOutput.Init(_mixer);
                }
                _audioOutput.Play();
                ApplyVolumes();
                Log("오디오 출력 시작");
            }
            catch (Exception ex)
            {
                Log($"오디오 출력 시작 실패: {ex.Message}");
            }
        }

        /// <summary>
        /// "오디오 출력 다시 시작" 버튼. WasapiOut을 완전히 버리고 새로 연다(장치를 다시 새로 잡는다).
        /// 신호(게이지)는 오는데 소리만 안 나는 증상이 있을 때, 앱을 통째로 껐다 켜지 않고
        /// 이 버튼만으로 같은 효과(오디오 장치를 새로 여는 것)를 내기 위한 것이다.
        /// MIDI 라우팅/엔진 상태는 그대로 두고 오디오 출력만 다시 만드므로 소리가 끊기지 않는다.
        /// </summary>
        private void OnRestartAudio(object sender, RoutedEventArgs e)
        {
            try
            {
                _audioOutput?.Stop();
                _audioOutput?.Dispose();
            }
            catch (Exception ex)
            {
                Log($"기존 오디오 출력 정리 중 오류(무시하고 계속): {ex.Message}");
            }
            _audioOutput = null;
            StartAudio();
        }

        private void StartMidiInput()
        {
            try
            {
                if (MidiInCombo.SelectedIndex < 0)
                {
                    Log("가상 입력 포트가 선택되지 않았습니다. loopMIDI 등을 설치 후 다시 실행하세요.");
                    return;
                }

                // 같은 포트에 이미 연결돼 있으면 그대로 둔다(다시 열면 그 사이에 오는 MIDI가 빠진다).
                if (_midiIn != null && _midiInIndex == MidiInCombo.SelectedIndex) return;

                _midiInIndex = -1;
                _midiIn?.Dispose(); // 다른 포트로 바꿨을 때 이전 연결 정리
                _midiIn = new RawMidiIn();
                // 녹음기가 먼저 받는다: 곡의 첫 음에서 녹음을 시작할 때, 그 음이 라우터 기록(상태)에 들어가기 전의 상태를 파일 앞에 넣는다
                _midiIn.ShortMessageReceived += (_, m) => FeedShort(m.status, m.data1, m.data2);
                _midiIn.SysExReceived += (_, data) => FeedSysEx(data);
                _midiIn.Open(MidiInCombo.SelectedIndex);
                _midiInIndex = MidiInCombo.SelectedIndex;
                Log("가상 MIDI 입력 연결 완료 - 대기 중 (SysEx 포함)");
            }
            catch (Exception ex)
            {
                Log($"MIDI 입력 연결 실패: {ex.Message}");
            }
        }

        private System.IO.StreamWriter? _traceWriter;
        // ---------------------------------------------------------------
        // 새 버전 안내 (자동 설치는 하지 않고, 있다는 것과 다운로드 페이지만 알려 준다)
        // ---------------------------------------------------------------
        private string _updateTag = "";

        private void StartUpdateCheck()
        {
            try
            {
                if (!_settings.CheckForUpdates) return;
                var current = UpdateChecker.CurrentVersion();
                // 지난번에 알게 된 새 버전이 아직 안 깔렸으면 접속 없이 바로 안내한다
                if (UpdateChecker.IsNewer(_settings.LatestKnownTag, current)) ShowUpdateNotice(_settings.LatestKnownTag);

                var wait = _settings.LastUpdateCheckFailed ? TimeSpan.FromHours(3) : TimeSpan.FromHours(24);
                var since = DateTime.UtcNow - _settings.LastUpdateCheckUtc;
                if (since >= TimeSpan.Zero && since < wait) return;   // 최근에 확인했다(시계가 뒤로 갔으면 다시 확인한다)
                _ = CheckForUpdatesAsync(current);
            }
            catch { /* 안내는 덤이다 - 어떤 문제도 앱 동작에 영향을 주지 않는다 */ }
        }

        private async System.Threading.Tasks.Task CheckForUpdatesAsync(Version current)
        {
            try
            {
                var (ok, tag) = await UpdateChecker.GetLatestTagAsync();   // 백그라운드에서 최대 5초, 끝나면 UI 스레드로 돌아온다
                _settings.LastUpdateCheckUtc = DateTime.UtcNow;
                _settings.LastUpdateCheckFailed = !ok;
                if (!ok || tag is null) return;
                _settings.LatestKnownTag = tag;
                if (UpdateCheck.IsChecked == true && UpdateChecker.IsNewer(tag, current)) ShowUpdateNotice(tag);
            }
            catch { }
        }

        private void ShowUpdateNotice(string tag)
        {
            if (UpdateChecker.ParseTag(tag) is null) return;
            _updateTag = tag;
            UpdateText.Text = Loc.T($"새 버전 {tag}이(가) 나왔습니다 (지금 v{UpdateChecker.CurrentVersion()}). ");
            UpdateLink.Inlines.Clear();
            UpdateLink.Inlines.Add(new System.Windows.Documents.Run(Loc.T("다운로드 페이지 열기")));
            UpdateNotice.Visibility = Visibility.Visible;
        }

        private void OnUpdateCheckChanged(object sender, RoutedEventArgs e)
        {
            if (!_uiReady) return;
            if (UpdateCheck.IsChecked != true) UpdateNotice.Visibility = Visibility.Collapsed;
            else if (UpdateChecker.IsNewer(_settings.LatestKnownTag, UpdateChecker.CurrentVersion())) ShowUpdateNotice(_settings.LatestKnownTag);
        }

        private void OnUpdateLinkClick(object sender, RoutedEventArgs e)
        {
            try
            {
                if (UpdateChecker.ParseTag(_updateTag) is null) return;
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(UpdateChecker.ReleasePageUrl(_updateTag)) { UseShellExecute = true });
            }
            catch { Log("다운로드 페이지를 열지 못했습니다. GitHub의 SPWare-WindSound Releases 페이지를 직접 여세요."); }
        }

        private int _stateSaveTick;
        private int _stateSaving;

        /// <summary>곡 설정 기록이 바뀌었으면 파일에 저장한다(다른 앱/다음 실행이 이어받게). 꺼질 때는 이걸 동기로 부른다.</summary>
        private void SaveMidiState()
        {
            if (!_router.StateDirty) return;
            var data = _router.ExportState();
            if (data != null) MidiStateStore.Save(data);
        }

        private void SaveMidiStateAsync()
        {
            if (!_router.StateDirty) return;
            if (System.Threading.Interlocked.Exchange(ref _stateSaving, 1) == 1) return;
            System.Threading.Tasks.Task.Run(() =>
            {
                try { SaveMidiState(); }
                finally { System.Threading.Interlocked.Exchange(ref _stateSaving, 0); }
            });
        }

        private bool _cleanedUp;

        // 공개판: 코드로 만드는 글자와 새 창을 영어로(한국어면 아무 일도 안 함)
        partial void TranslateHook(ref string text) => text = Loc.T(text);
        partial void AuxWindowLoaded(Window window)
        {
            Loc.TranslateTree(window);          // 접혀 있는 하위 항목까지(논리 트리) + 누락 점검 덤프
            Loc.TranslateVisualTree(window);    // 템플릿이 만든 요소
        }

        /// <summary>
        /// 닫히는 중(취소되지 않았을 때)에 설정 저장과 엔진 정리를 끝낸다. WPF가 창을 닫은 뒤 내부 종료 처리에서 예외를 던지면
        /// OnClosed가 실행되지 않아 설정 저장과 SC-55 백업 저장이 빠질 수 있어서, 그 영향을 받지 않는 Closing 단계에서 한다.
        /// </summary>
        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            // 닫기(X, Alt+F4)는 종료가 아니라 트레이로 보낸다. 진짜 종료는 [종료] 메뉴나 로그오프/시스템 종료일 때만.
            if (!_exiting)
            {
                e.Cancel = true;
                HideToTray();
                return;
            }
            base.OnClosing(e);
            if (!e.Cancel) ShutdownCleanup();
        }

        protected override void OnClosed(EventArgs e)
        {
            ShutdownCleanup();   // 이미 했으면 건너뛴다
            base.OnClosed(e);
        }

        private void ShutdownCleanup()
        {
            if (_cleanedUp) return;
            _cleanedUp = true;
            App.ShuttingDown = true;

            try { WaitOpenTasks(); } catch { }              // 열리는 도중에 닫지 않는다
            try { _playerWin?.ForceClose(); } catch { }     // 재생을 멈추고 목록/음량을 설정에 담는다(아래 저장보다 먼저)

            // 각 단계가 서로의 실패에 막히지 않게 따로 감싼다(설정 저장이 실패해도 엔진 정리는 해야 한다).
            try
            {
                if (!_uiReady) throw new OperationCanceledException();   // 화면에 설정을 다 올리기 전에 닫혔다: 빈 화면 값으로 덮어쓰지 않는다
                SaveWindowSize();
                int contrast = _sc55.GetLcdContrast();
                if (contrast >= 1) _settings.Sc55LcdContrast = contrast; // 펌웨어 메뉴에서 맞춘 LCD 대비 기억
                CaptureUiToSettings();
                _settings.Save();
            }
            catch { /* 설정 저장 실패 - 종료는 계속 */ }

            // 열어둔 네이티브 자원(MIDI 핸들, 오디오 출력, 엔진 컨텍스트)을 정리합니다.
            try { _displayPollTimer.Stop(); } catch { }
            try { _midiIn?.Dispose(); } catch { }        // 새 MIDI가 엔진으로 들어가지 않게 먼저 끊는다
            try { SaveMidiState(); } catch { }           // 다른 앱/다음 실행이 곡 설정을 이어받게 마지막 기록을 저장
            try { _recorder.Shutdown(); _mixer.RecordTap = null; } catch { }   // 녹음 중이면 멈추고 저장이 끝나길 기다린다
            try { _mixer.Stop(); } catch { }             // 진행 중인 렌더가 끝나길 기다리고 이후는 무음
            try { _audioOutput?.Stop(); } catch { }
            try { _audioOutput?.Dispose(); } catch { }
            try { _mt32.Dispose(); } catch { }
            try { _cm32.Dispose(); } catch { }
            try { _sc55.Dispose(); } catch { }           // 백업 SRAM(memory.bin0)을 여기서 저장한다
        }

        private void Log(string message) => LogList.Items.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {Loc.T(message)}");
    }
}
