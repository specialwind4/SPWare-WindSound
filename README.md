# SPWare Wind Sound

**English** | [한국어](#한국어)

A small Windows (WPF, .NET 8) app that plays MIDI from games and sequencers through two software sound-module emulators:

| Name in the app | What it is | Based on |
|---|---|---|
| **SPE3** | MT-32 compatible sound emulator | [Munt](https://github.com/munt/munt) (mt32emu) |
| **SPE5** | SC-55mkII compatible sound emulator | [Nuked-SC55](https://github.com/nukeykt/Nuked-SC55) |

Incoming MIDI arrives through a virtual MIDI port (e.g. [loopMIDI](https://www.tobias-erichsen.de/software/loopmidi.html)), is routed per channel to one of the engines, and is played through WASAPI. The window shows the front panel of each engine (LCD, buttons, volume knob).

> **No ROMs are included and none may be committed to this repository.** The emulators need ROM data dumped from hardware you own. See `Roms/ROMS_README.txt` in the release package for the folder and file names.

## Download

Get the ready-to-run package from the **Releases** page (`SPWare.WindSound_public.zip`). No .NET installation is needed.

## Build from source

Requirements: Windows 10/11 x64, [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet publish SPWare.VirtualSoundCanvas.csproj -c Release -r win-x64
```

The output is a single `SPWare.WindSound.exe` in `bin/Release/net8.0-windows/win-x64/publish/`.
The prebuilt native libraries (`Native/x64/mt32_wrap.dll`, `nuked_sc55_wrap.dll`) are built from the sources in `native-src/` (see below).

## Native libraries and licenses

* `Native/x64/mt32_wrap.dll` – mt32emu (Munt, **LGPL-2.1-or-later**) plus a thin C wrapper. Source: `native-src/munt-mt32emu-wrap-source.zip`.
* `Native/x64/nuked_sc55_wrap.dll` – modified Nuked-SC55 (**original MAME license: no selling, no commercial use; modified versions must ship their complete source**). Source: `native-src/Nuked-SC55-wrap-source.zip`.
* NAudio (MIT).

This project's own code is licensed under the **[PolyForm Noncommercial License 1.0.0](LICENSE)** (free for noncommercial use; no selling, no commercial use). This also matches the Nuked-SC55 condition below. Third-party components keep their own licenses (texts in `Licenses/` and inside the source zips).

Roland and its product names are trademarks of Roland Corporation. This project is not affiliated with, sponsored by or endorsed by Roland.

## Language

The UI is available in English and Korean (Settings → Language). *Auto* follows your Windows language.

## Changes

* **1.0.9** – New [Player] button: a separate window that plays MIDI files (.mid, .midi, .kar, .rmi) directly. Drop files or folders onto it (or use the buttons at the top left) to build a playlist that shows title, folder, length and mode, and click a column header to sort it. It has play / pause, stop, previous / next song, a position bar, tempo (25-400%), volume and repeat (off / all / one song), a black info panel (bar / beat / tick, BPM, time signature), 16 channel level meters and an 88-key keyboard. Pick a channel to see its instrument and click it to change the instrument of that channel on the fly. Compact view hides the keyboard and the playlist. The sound goes to the built-in sound modules by default, on the same path as the virtual MIDI input, so MIDI type auto-detection, channel assignment and [Record] work with it; the gear button switches to any Windows MIDI output device (loopMIDI, an external module, ...). Closing the player window does not stop playback; quitting the app does, and minimizing the app to the tray hides the player with it. Also: pressing Start (or starting with auto start, or pressing Play in the player for the first time) no longer freezes the window for several seconds - the sound modules now load in the background and the player waits for them before it plays. Fixed: the SPE5 display could stop the app when MIDI arrived from a thread other than the window's.
* **1.0.8** – The title bar is now dark and drawn by the app (minimize and close buttons on the right). The row of tabs is gone: click the icon at the left of the title bar to open a menu. Module chooses which device (SPE3L / SPE3 / SPE5) is shown. Size scales the whole window to 50%, 75%, 100%, 125%, 150% or 200%; dragging the window edge does the same (front panel, text and buttons all get bigger or smaller by the same ratio, never below 50%), and the size is remembered. Settings and Help now open as separate windows. The X button no longer quits: the app hides to the notification area (tray) and the tray icon opens it again; use Exit in the icon menu or the tray icon's right-click menu to quit (starting the app a second time also brings the hidden window back). Fixed: the text of the [Record] button was cut off in English.
* **1.0.7** – Recording: the new [● Record] button saves the music you are listening to, as a MIDI file (.mid) and/or an MP3 (choose under Settings > Recording; files go to Music\SPWare WindSound by default). Per-song auto save starts when a song starts and saves one file per song when it ends or the next one starts; for game music that loops forever it finds where the notes start over and saves just one cycle, and it does not save the same song twice. Manual mode records everything from Record to Stop. The MIDI file begins with the setup the song had already sent, so it sounds the same even if you started in the middle. The MP3 is normalized to -1 dB and does not depend on the master volume. When looping music is cut to one cycle, the MP3 keeps 8 more seconds that fade out smoothly and the MIDI lets held notes ring out, so the end does not sound chopped off. The MP3 is made with the built-in Windows encoder (192 kbps; if it is not available a WAV file is saved instead). Songs shorter than 2.5 seconds (jingles) are not saved, and music whose notes change every time it loops may not be recognized as a loop - use manual mode for those. SPE3L (CM-32L) now runs as its own engine, separate from SPE3 (MT-32), so both can be on at the same time (each has its own ROM folder, volume and power switch; choose where the MIDI goes with the MIDI type or per-channel assignment). A MIDI type you chose by hand as SPE3L (CM-32L) is no longer switched to SPE3 when the automatic detection sees an MT-32 SysEx message. Settings saved by older versions with CM-32L (MIDI type, default engine, channel assignments) are moved over automatically. For reference: each extra engine that is open uses a little more CPU (about 5% of one core when idle, up to about 15% while playing). The bundled Munt emulator is updated to 2.8.6 (fixes a crash-risk bug when a game sends a fragmented SysEx message, and some small inaccuracies in the sound rendering). The top buttons are now one row (Settings, Help, Record, Start). In the engine list SPE3L (CM-32L) comes first, the "Start automatically when the app opens" checkbox moved to the top of Settings, and the MIDI type list follows the same order.
* **1.0.6** – New SPE3L tab: a front panel (beige body, volume knob, MIDI MESSAGE and POWER lamps) for the CM-32L-compatible sound set, as the first tab. SPE3L and SPE3 are one engine with different ROM sets, so choosing the tab (or the ROM set list) switches the set - and if the engine is already running it takes effect immediately, keeping the song that is playing. If the new set cannot be opened the old one keeps playing and the tab goes back. The SPE3 / SPE3L volume knob and the SPE3 volume slider in Settings now move together (before, the knob and the slider were separate), and the saved volume no longer jumps to 100 at start. The power switch on the SPE3L panel works now: it is a push-lock button that turns the SPE3 engine off (button out) and on (button in), the lamps follow, and switching on starts from a clean state like the real unit.
* **1.0.5** – Fixed silence or wrong instruments after changing the MT-32 ROM set (for example CM-32L -> MT-32). Start now reopens only what changed, a reopened or newly started engine picks up the setup that is playing at that moment (including held notes), the old engine keeps playing if the new ROMs cannot be opened, and the previous synth instance is released instead of piling up.
* **1.0.4** – The program can now tell you when a new version has been released. Once a day (in the background, with a 5-second limit) it asks GitHub's public API for the latest release number; if it is newer than yours, a notice with a link to the download page appears above the Start button. Nothing is downloaded or installed automatically. No personal data or settings are sent (GitHub sees your IP address, as with any web request), and if you are offline or GitHub does not answer, nothing happens. Turn it off with the "Check for new versions" checkbox. The window title now shows the version (e.g. "SPWare Wind Sound v1.0.4").
* **1.0.3** – Fixed an empty/wrong sound after you manually switch the MIDI type or default engine while a game is running (for example a game that uploads its own instruments after selecting a program). The song setup is now re-sent to the new engine in the same order it originally arrived. The song setup is also saved to `%AppData%\SPWare\LastMidiState.bin` and picked up again when the program starts (up to 12 hours later), so closing the program and starting it again - or another SPWare version - while a game or MIDI player keeps running no longer leaves the sound empty. If the type was switched to SPE3 by a game and a song is then resumed from the middle (no GM On / GS Reset is sent), the program now switches back to the previous type when several messages that SPE3 does not know (bank select, sound-controller / reverb CCs, notes on channels it has no part for) arrive within a fraction of a second (auto-detect on), and the song setup it already sent is carried over to the engine it returns to. Notes on channels a game has muted are ignored. Switching the type by hand while a game is running (for example a game such as Monkey Island that sends no SysEx, so it has to be switched to SPE3 by hand) now carries over that game's own setup and re-plays the notes that are being held, so the music no longer sounds thin after the switch; going back to a game after listening to a song restores the game's setup, not the song's. Pausing a song, playing a game, closing it and resuming the song (with no reset from the player) now returns to the song with its own volumes every time, even after several round trips. Starting the program a second time while it is already running no longer resets its settings (auto start was turned off and the MIDI input was cleared).
* **1.0.2** – Fixed the "missing sounds" when you change the MIDI type or the default engine (SPE3 ↔ SPE5) while a song is playing: the new engine now receives the song's current setup (instrument, volume, pan, effects). Auto-detected switches at the start of a song are unchanged.
* **1.0.1** – Fixed a crash that could happen when closing the program (use-after-free in the MT-32 wrapper's `mt32_destroy`). Settings and the SC-55 backup are now saved before shutdown even if the framework fails while closing.
* **1.0.0** – First release.

---

## 한국어

게임/시퀀서의 MIDI를 두 가지 소프트웨어 음원 에뮬레이터로 재생하는 Windows(WPF, .NET 8) 프로그램입니다.

* **SPE3** – MT-32 호환 음원 에뮬레이터 ([Munt](https://github.com/munt/munt) 기반)
* **SPE5** – SC-55mkII 호환 음원 에뮬레이터 ([Nuked-SC55](https://github.com/nukeykt/Nuked-SC55) 기반)

가상 MIDI 포트(loopMIDI 등)로 들어온 MIDI를 채널별로 엔진에 나눠 보내고 WASAPI로 재생합니다. 각 엔진의 앞판(LCD, 버튼, 볼륨 노브)이 화면에 나옵니다.

> **ROM은 포함되어 있지 않으며, 이 저장소에 올려서도 안 됩니다.** 본인이 가진 기기에서 직접 준비하세요. 폴더/파일 이름은 릴리스 패키지의 `Roms/ROMS_README.txt`에 있습니다.

* **내려받기**: Releases 페이지의 `SPWare.WindSound_public.zip` (.NET 설치 불필요)
* **빌드**: .NET 8 SDK 설치 후 `dotnet publish SPWare.VirtualSoundCanvas.csproj -c Release -r win-x64`
* **라이선스**: 이 프로젝트의 코드는 **PolyForm Noncommercial 1.0.0**([LICENSE](LICENSE))입니다 - 비상업적 사용만 가능하고 판매/상업적 사용은 안 됩니다(Nuked-SC55의 MAME 라이선스 조건과도 같은 방향). Munt는 LGPL-2.1 이상이며, 외부 구성요소는 각자의 라이선스를 따릅니다. 네이티브 DLL의 소스는 `native-src/`에 있습니다.
* Roland 및 제품명은 Roland Corporation의 상표이며, 이 프로젝트는 Roland와 제휴/후원/승인 관계가 없습니다.
* 화면 언어는 설정 → Language / 언어 에서 바꿀 수 있습니다(Auto = 윈도 언어).

Copyright (c) SPWare (Special Wind Software)

## 변경 사항

* **1.0.9** – 새 [플레이어] 단추: MIDI 파일(.mid, .midi, .kar, .rmi)을 바로 재생하는 별도의 창이 열립니다. 파일이나 폴더를 창에 끌어다 놓거나 왼쪽 위 단추로 열면 제목, 폴더, 길이, 모드가 보이는 재생 목록이 만들어지고, 머리글을 누르면 그 열로 정렬합니다. 재생 / 일시정지, 정지, 이전 / 다음 곡, 위치 막대, 템포(25~400%), 음량, 반복(없음 / 전체 / 한 곡), 검은 정보창(마디 / 박 / 틱, BPM, 박자), 채널 16개 레벨 표시, 88건반이 있습니다. 채널을 고르면 그 채널의 지금 음색이 보이고, 눌러서 그 채널의 음색을 바로 바꿀 수 있습니다. 간략 보기는 건반과 재생 목록을 접습니다. 소리는 기본으로 앱 안의 소리 모듈로 가며 가상 MIDI 입력과 같은 길로 들어가므로 MIDI 종류 자동 감지, 채널 배정, [녹음]이 그대로 적용됩니다. 톱니바퀴 단추로 Windows의 MIDI 출력 장치(loopMIDI, 외부 모듈 등)로 바꿀 수 있습니다. 플레이어 창을 닫아도 재생은 계속되고 앱을 끝내면 멈추며, 앱을 트레이로 보내면 플레이어도 같이 숨습니다. 또한 [시작]을 누를 때(자동 시작, 플레이어에서 처음 재생할 때 포함) 소리 모듈을 불러오는 몇 초 동안 창이 멈추던 문제를 고쳤습니다. 이제 뒤에서 불러오고, 플레이어는 다 켜진 뒤에 재생합니다. 고친 것: 창 밖의 스레드에서 MIDI가 들어올 때 SPE5 화면이 앱을 멈추게 할 수 있던 문제.
* **1.0.8** – 타이틀바를 어두운 색으로 직접 그렸습니다(오른쪽에 최소화/닫기). 위쪽 탭 줄은 없어졌고, 타이틀바 왼쪽 아이콘을 누르면 메뉴가 나옵니다. [모듈]에서 화면에 보일 장치(SPE3L / SPE3 / SPE5)를 고르고, [크기]로 창 전체를 50%, 75%, 100%, 125%, 150%, 200%로 키우거나 줄일 수 있습니다. 창 가장자리를 끌어도 같은 비율로 커지고 작아지며(앞판, 글자, 버튼이 함께, 50%보다 작게는 안 됨) 고른 크기는 기억합니다. 설정과 도움말은 별도의 창으로 열립니다. X 버튼은 이제 종료가 아니라 알림 영역(트레이)으로 숨기며, 트레이 아이콘을 누르면 다시 열립니다. 끝내려면 아이콘 메뉴나 트레이 아이콘 오른쪽 단추 메뉴의 [종료]를 누르세요(앱을 한 번 더 실행해도 숨은 창이 열립니다). 고침: 영어 화면에서 [Record] 단추의 글자가 잘리던 것.
* **1.0.7** – 녹음: 새 [● 녹음] 버튼으로 지금 듣는 음악을 MIDI 파일(.mid)과 MP3로 저장합니다(설정 > 녹음에서 고르며, 기본 저장 위치는 음악\SPWare WindSound). 곡 단위 자동 저장은 곡이 시작될 때 녹음을 시작해서 곡이 끝나거나 다음 곡이 시작되면 한 곡씩 저장하고, 계속 반복되는 게임 음악은 같은 음들이 되풀이되기 시작한 곳을 찾아 한 사이클만 저장하며, 같은 곡을 두 번 저장하지 않습니다. 수동 방식은 녹음을 누른 때부터 정지할 때까지 그대로 저장합니다. MIDI 파일 맨 앞에는 곡이 이미 보내 둔 설정을 넣어 중간부터 녹음해도 같은 소리로 재생됩니다. MP3는 -1 dB에 맞춰 저장하며 마스터 볼륨과 무관합니다. 반복 음악을 한 사이클로 자를 때는 MP3에 8초를 더 넣어 서서히 줄이고 MIDI는 걸쳐 있던 음을 끝까지 울리게 해서, 끝이 뚝 끊기는 느낌이 없습니다. MP3는 윈도 내장 인코더로 만들며(192 kbps, 쓸 수 없으면 대신 WAV로 저장), 2.5초보다 짧은 곡(징글)은 저장하지 않고, 반복할 때마다 음이 조금씩 달라지는 음악은 반복으로 인식하지 못할 수 있으니 그때는 수동 방식을 쓰세요. SPE3L(CM-32L)이 SPE3(MT-32)와 따로 도는 엔진이 되어 두 장치를 동시에 켜 둘 수 있습니다(ROM 폴더, 음량, 전원 스위치도 각각이며, MIDI를 어디로 보낼지는 MIDI 종류나 채널별 배정으로 고릅니다). MIDI 종류를 직접 SPE3L(CM-32L)로 고르면 MT-32 SysEx가 들어와도 자동 감지가 SPE3로 바꾸지 않습니다. 예전 버전에서 CM-32L로 저장해 둔 설정(MIDI 종류, 기본 엔진, 채널 배정)은 자동으로 옮겨집니다. 참고: 엔진을 하나 더 열면 CPU를 조금 더 씁니다(쉴 때 한 코어의 약 5%, 연주 중 최대 약 15%). 내장 Munt 에뮬레이터를 2.8.6으로 올렸습니다(게임이 SysEx를 조각 내서 보낼 때 생길 수 있던 오류와 소리 계산의 작은 부정확함을 고침). 위쪽 버튼을 한 줄(설정, 도움말, 녹음, 시작)로 정리했습니다. 엔진 목록은 SPE3L(CM-32L)이 맨 위에 오고, 설정의 "앱을 켜면 자동으로 시작" 체크박스를 맨 위로 올렸으며, MIDI 종류 목록도 같은 순서로 맞췄습니다.
* **1.0.6** – 새 SPE3L 탭: CM-32L 호환 음색 세트용 앞판(베이지 본체, 볼륨 노브, MIDI MESSAGE · POWER 램프)이 첫 번째 탭으로 생겼습니다. SPE3L과 SPE3는 같은 엔진에 ROM 세트만 다른 것이라, 탭(또는 ROM 세트 목록)을 고르면 세트가 바뀌고, 이미 시작된 상태면 바로 적용되며 재생 중인 곡은 이어집니다. 새 세트를 열지 못하면 이전 소리가 그대로 나고 탭도 되돌아갑니다. SPE3 / SPE3L 볼륨 노브와 설정의 SPE3 음량 슬라이더가 이제 같이 움직이고(전에는 따로였습니다), 저장해 둔 볼륨이 시작할 때 100으로 튀던 문제도 고쳤습니다. SPE3L 패널의 전원 스위치도 이제 동작합니다: 누름 잠금 버튼이라 눌러 들어가면 켜지고 다시 누르면 튀어나오며 꺼지고, 램프가 따라가며, 켤 때는 실기처럼 처음 상태로 시작합니다.
* **1.0.5** – MT-32 ROM 세트를 바꾼 뒤(예: CM-32L -> MT-32) 소리가 비거나 악기가 달라지던 문제를 고쳤습니다. 시작 버튼은 바뀐 것만 다시 열고, 다시 열리거나 새로 켜진 엔진은 그 순간 연주 중인 설정(눌려 있던 음 포함)을 이어받으며, 새 ROM을 열지 못하면 이전 엔진이 계속 소리를 내고, 이전 신디 인스턴스는 쌓이지 않고 해제됩니다.
* **1.0.4** – 새 버전이 나오면 알려 줍니다. 하루에 한 번(백그라운드, 5초 제한) GitHub 공개 API에서 최신 릴리스 번호만 확인하고, 지금 버전보다 새 것이면 시작 버튼 위에 안내와 다운로드 페이지 링크를 보여 줍니다. 자동으로 내려받거나 설치하지 않습니다. 개인 정보나 설정은 보내지 않고(GitHub는 일반 웹 요청처럼 IP 주소만 봅니다), 인터넷이 없거나 응답이 없으면 아무 일도 일어나지 않습니다. "새 버전 확인" 체크를 끄면 접속하지 않습니다. 창 제목에 버전이 표시됩니다(예: "SPWare Wind Sound v1.0.4").
* **1.0.3** – 게임을 실행하는 도중 MIDI 종류나 기본 엔진을 손으로 바꾸면 소리가 비거나 다르게 나던 문제를 고쳤습니다(음색 선택 뒤에 게임이 자기 음색을 올리는 방식 등). 곡의 설정을 새 엔진에 원래 도착한 순서 그대로 다시 보냅니다. 또 곡의 설정을 `%AppData%\SPWare\LastMidiState.bin`에 저장해 두었다가 프로그램을 켤 때(12시간 이내) 다시 이어받습니다. 게임이나 MIDI 플레이어를 켜 둔 채 프로그램을 껐다 켜거나 다른 SPWare 버전으로 바꿔도 소리가 비지 않습니다. 게임 때문에 SPE3로 바뀐 뒤 곡을 중간부터 재생해서 GM On / GS Reset이 오지 않아도, 뱅크 셀렉트나 리버브 CC, SPE3 파트가 없는 채널의 음표 같은 SPE3가 모르는 메시지가 짧은 시간에 여러 개 오면 원래 종류로 자동으로 돌아가고, 곡이 이미 보낸 설정도 함께 이어받습니다(자동 감지 켜짐). 게임이 꺼 둔 채널의 음표는 무시합니다. 게임 도중에 손으로 종류를 바꿀 때(원숭이섬처럼 SysEx를 안 보내서 손으로 SPE3를 골라야 하는 게임) 그 게임의 설정을 이어받고 눌려 있던 음을 다시 울려서, 바꾼 직후 소리가 비지 않습니다. 곡을 듣다가 게임으로 돌아와도 곡이 아니라 게임의 설정을 되돌립니다. 곡을 일시정지하고 게임을 하다 끈 뒤 곡을 이어서 재생해도(플레이어가 리셋을 안 보내도) 몇 번을 왕복하든 곡의 음량 그대로 돌아옵니다. 프로그램이 켜져 있는데 한 번 더 실행해도 설정이 초기화되지 않습니다(자동 시작이 꺼지고 MIDI 입력이 지워지던 문제).
* **1.0.2** – 곡을 재생하는 도중에 MIDI 종류나 기본 엔진(SPE3 ↔ SPE5)을 바꾸면 소리가 빠지던 문제를 고쳤습니다. 새 엔진이 곡의 현재 설정(음색, 음량, 팬, 이펙트)을 이어받습니다. 곡이 시작될 때 자동으로 바뀌는 경우는 그대로입니다.
* **1.0.1** – 프로그램을 끌 때 비정상 종료될 수 있던 문제를 고쳤습니다(MT-32 래퍼 `mt32_destroy`의 해제 후 사용). 프레임워크가 종료 중 오류를 내도 설정과 SC-55 백업이 먼저 저장됩니다.
* **1.0.0** – 첫 릴리스.
