# لقطة · Laqta

تطبيق ويندوز لتصوير الشاشة: تسجيل فيديو، **إعادة فورية** (اضغط زر واحفظ اللي صار قبل دقيقتين)، ولقطات شاشة — مع **مسار صوت منفصل لكل مصدر** داخل نفس ملف الفيديو.

A Windows screen recorder with **instant replay**, screenshots, and a **separate audio track per source** (game, microphone, Discord, browser) inside one MP4.

<p align="center">
  <a href="https://github.com/Kldld511/laqta/releases/latest"><img src="https://img.shields.io/github/v/release/Kldld511/laqta?label=%D8%AA%D8%AD%D9%85%D9%8A%D9%84%20%C2%B7%20Download&color=7C5CFF&style=for-the-badge" alt="Download"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-2DD4A7?style=for-the-badge" alt="Windows 10 | 11">
  <img src="https://img.shields.io/github/license/Kldld511/laqta?style=for-the-badge&color=272B36" alt="License">
</p>

![لقطة](docs/hero-ar.png)

**[English below ↓](#english)**

## المميزات

- **مسارات صوت منفصلة** في نفس المقطع: صوت اللعبة، المايك، ديسكورد، المتصفح — ومسار خامس مدموج عشان المقطع يشتغل بكل أصواته في أي مشغّل. في برامج المونتاج (Premiere / DaVinci Resolve) يطلع كل مسار لحاله.
- **إعادة فورية**: التطبيق يصوّر بالخلفية دائماً، واختصار واحد يحفظ آخر 30 ثانية إلى 10 دقائق.
- **تسجيل عادي** بزر بدء/إيقاف، و**لقطة شاشة** فورية PNG.
- ترميز بكرت الشاشة (NVENC / AMF / Quick Sync) مع اختيار تلقائي، وx264 كبديل.
- الحفظ فوري بدون إعادة ترميز.
- اختصارات عامة تشتغل داخل الألعاب، قابلة للتغيير.
- واجهة داكنة بالعربية والإنجليزية، ويشتغل من شريط المهام.
- **مجلد لكل لعبة** تلقائياً للمقاطع واللقطات.
- **تطبيق جوال (اختياري):** تشوف مقاطعك من جوالك وتحفظها في الصور. كل شي يظل على جهازك.
- **يشتغل مع تشغيل الكمبيوتر** (تقدر تطفيه).

| الوظيفة | الاختصار الافتراضي |
| --- | --- |
| بدء / إيقاف التسجيل | `Ctrl+F9` |
| حفظ الإعادة الفورية | `Ctrl+F10` |
| لقطة شاشة | `Ctrl+F12` |

![الإعادة الفورية](docs/replay-ar.png)

![مسارات صوت منفصلة](docs/tracks-ar.png)

![المعرض](docs/gallery-ar.png)

## التثبيت · Install

نزّل **[LaqtaSetup.exe](https://github.com/Kldld511/laqta/releases/latest)** وشغّله. ملف واحد فيه كل شي (حتى FFmpeg)، ما يحتاج تثبيت .NET ولا أي برنامج ثاني. تختار اللغة ومكان التثبيت وتشغيله مع الويندوز.

Download **[LaqtaSetup.exe](https://github.com/Kldld511/laqta/releases/latest)** and run it. One file with everything inside (FFmpeg included): no .NET or other installs. Pick the language, the install folder and whether it starts with Windows.

> إذا طلع «Windows protected your PC» اضغط **More info** ثم **Run anyway** (الملف مو موقّع بشهادة مدفوعة).

المتطلبات: Windows 10 (2004 أو أحدث) أو Windows 11.

![التثبيت](docs/install-ar.png)

## التشغيل من المصدر · Build from source

```
dotnet run --project src/Laqta -c Release
```

يحتاج [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)، و FFmpeg في PATH (`winget install Gyan.FFmpeg`) أثناء التطوير.

لبناء ملف التثبيت (FFmpeg داخل الملف):

```
.\tools\make-setup.ps1 -Ffmpeg "C:\path\to\ffmpeg.exe"
```

## English

![Laqta](docs/hero-en.png)

Laqta is a free, open-source screen recorder for Windows, made for gaming clips.

- **Instant replay:** it records in the background, and one key saves the last 30 seconds to 10 minutes.
- **Separate audio tracks:** game, mic, Discord and browser each on their own track inside one MP4, plus a mixed track that plays anywhere.
- **GPU encoding** (NVENC / AMF / Quick Sync) keeps your games smooth; saving is instant, with no re-encoding.
- **A folder per game**, a built-in gallery, and an optional phone app. Everything stays on your PC.
- **One-file installer** in Arabic and English, with an optional start with Windows.

![Instant replay](docs/replay-en.png)

![Separate audio tracks](docs/tracks-en.png)

![Gallery](docs/gallery-en.png)

![Install](docs/install-en.png)

**[Download LaqtaSetup.exe](https://github.com/Kldld511/laqta/releases/latest)**

## How it works

- **Video** — FFmpeg grabs the desktop with the Desktop Duplication API (`ddagrab`) and encodes on the GPU. At startup Laqta test-encodes a few frames with each capture/encoder combination and keeps the first that works.
- **Audio** — each track is a WASAPI capture: the microphone directly, and the game / Discord / browser through *process loopback*, which hears only one process tree. A clock-driven mixer interleaves all tracks into a single multichannel PCM stream over a named pipe, so tracks stay sample-locked; FFmpeg splits the channels back into separate AAC tracks.
- **Instant replay and recording** — FFmpeg continuously writes 4-second MPEG-TS segments to a rolling buffer in `%LOCALAPPDATA%\Laqta\buffer`. Saving a replay or stopping a recording just stream-copies the matching time range into an MP4, so it takes a moment regardless of quality.
- **Game detection** — in Auto mode the game track follows the focused app (ignoring Discord, browsers and shell windows) and sticks to a fullscreen app once it has seen one. You can also pick the app by hand.


## Known limits

- Only monitors attached to the primary GPU are listed.
- Exclusive-fullscreen games may not be visible to Desktop Duplication; use borderless/windowed fullscreen.
- Protected (DRM) video is black in captures, as with every screen recorder.
- A browser opened *by* Discord (clicking a link while no browser is running) counts as part of Discord's process tree.

## Developer checks

```
Laqta.exe --selftest <folder> [gameProcessName]   # headless capture → replay → recording → screenshot
Laqta.exe --snapshot <folder>                     # render every page to PNG in both languages
tools/hotkey-test.ps1                             # live global-hotkey test against the real app
```

## Third-party

Release builds include **FFmpeg** (https://ffmpeg.org), licensed under the GPLv3 (build by gyan.dev). Its source code is available from https://ffmpeg.org/download.html.
