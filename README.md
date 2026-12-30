# MKV Prep

MKV Prep is a Windows desktop app for preparing Matroska files. Choose the tracks you want to keep, import audio and subtitles, adjust subtitle timing live during playback, and create new audio tracks by encoding existing ones with a codec of your choice. MKV Prep copies retained tracks as-is into a new MKV and opens source files read-only.

## Get started on Windows

1. Install the .NET Desktop Runtime 10 for Windows x64, MKVToolNix, and FFmpeg with FFprobe. [Get .NET](https://dotnet.microsoft.com/download/dotnet/10.0) · [Get MKVToolNix](https://mkvtoolnix.download/downloads.html#windows) · [Get FFmpeg](https://ffmpeg.org/download.html)
2. Build the app using the instructions under [Build and test](#build-and-test). Open `artifacts/MkvPrep-win-x64/MkvPrep.exe` and keep the files in that folder together.
3. Open **Tools** if the app needs help finding `ffmpeg.exe`, `ffprobe.exe`, `mkvmerge.exe`, or `mkvextract.exe`. MKV Prep looks on `PATH` and in common Windows locations.

Install VLC for Windows x64 to enable playback preview. MKV Prep detects it in standard locations. For a portable installation, set `MKVPREP_VLC_DIR` to the folder containing `libvlc.dll`, `libvlccore.dll`, and `plugins`. [Get VLC](https://www.videolan.org/vlc/)

For richer technical reports, install the MediaInfo **CLI** and make `MediaInfo.exe` available on `PATH` or in `tools/MediaInfo` beside the app. The built-in reports use MKVToolNix and FFprobe data when the CLI is unavailable. [Get MediaInfo](https://mediaarea.net/en/MediaInfo/Download/Windows)

## Prepare an MKV

1. Use **Open MKV…** or drop an MKV or WebM onto the window. Each project tab has its own track list and produces one MKV. Use **+** to open another project and the tab's **×** to close it.
2. In **Tracks**, check the tracks to keep and clear the ones to skip. Use **Import file…** to bring in media from other files, **Generate audio track…** to add a new encode, or **Preview…** to check playback and subtitle timing.
3. In **Output**, set the destination and verification mode. The default filename ends in `- prepared.mkv`. You can write to the source folder with a different filename. MKV Prep rejects existing destinations, including the source file.
4. Click **Start multiplexing**, review the track order, estimated disk use, and warnings, then choose **Confirm plan**. If a job is running, the button becomes **Add to queue**.

### Projects and source files

Dropping one MKV or WebM onto an empty project opens it immediately. When the **Add media files** dialog appears, you can add the files to the current project, put them together in a new project, or open separate projects. Each new project starts with an MKV or WebM. Use **Import file…** after opening a project to add other media, including MP4, raw audio, or subtitle files supported by MKVToolNix. Common subtitle formats include SRT, ASS, SSA, and PGS.

The **Files** tab lists inputs with their filename, extension, folder, duration, bitrate, size, and track counts. The base MKV or WebM supplies the project's chapters, attachments, and tags. Other files contribute the tracks you include.

### Tracks and technical information

- The checkbox in the header includes or excludes all tracks. It shows a dash when only some are included.
- Track IDs are unique within the project. **Origin** shows the source filename or **Generated**. Selecting a generated track shows the ID of the audio it came from.
- Tracks are grouped by type in video, audio, and subtitle order. Right-click a track and choose **Move up** or **Move down** to reorder it within its group. Drag column dividers to resize them.
- Click a track's language to search for a language and region. Existing BCP 47 tags such as `es-419` are preserved unless you edit them. You can also edit the name, **Default** and **Forced** flags, and **Delay (ms)**. Positive delays move playback later. **Restore all…** asks for confirmation before resetting the settings of every track in the current project.
- Use **Keep chapters**, **Keep attachments**, and **Keep tags** to choose what to carry over from the base file. PGS subtitles remain image-based. Timing adjustments are fixed offsets.
- Click the information icon at the end of a track or file row to open its technical report. The search box at the top filters both field names and values. Track bitrate and size are shown when the inspection data supports them. Generated track sizes are estimates before encoding.

### Preview and device profiles

**Preview…** plays the included, playable video, audio, and subtitle tracks, including supported imports. A generated track becomes available to preview once it exists as a file and you open or import it. To adjust subtitle timing, select a subtitle track, enter a delay in milliseconds or use the 100 ms buttons, then click **Apply** to save the changes to the output plan. Closing the window discards edits you have not applied.

Use **Profiles…** to save a device's supported video and audio codecs, subtitle formats, languages, and HDR capabilities. Leave fields unknown if you are unsure. Select a profile near the project header to see the compatibility summary and the **Profile compatible** indicators on each track. A profile can also set defaults for generated audio. HDR settings affect compatibility reporting. Retained video is copied as encoded, including the Dolby Vision data carried in its video bitstream.

## Generate audio

Choose **Generate audio track…** from the toolbar or an audio track's right-click menu. The dialog preselects the relevant source when an audio track is selected. Otherwise, choose one from **Source track**. Pick an output codec, channel configuration, and bitrate, then click **Apply**. Right-click a generated track and choose **Edit…** to revise it. You can add multiple versions from the same source and keep the source track alongside them.

Standard options include AC3, E-AC3, AAC, Opus, MP3, and lossless FLAC, depending on the available encoders. The dialog offers supported bitrates for the selected channel layout and sample rate. **Recommended** is a starting point based on the source and output settings. FLAC chooses its bitrate automatically. A downmix requires confirmation, and the dialog shows any resampling. Standard encoders turn Atmos sources into channel-based audio. Use **E-AC3 Atmos** for an object-based conversion.

### E-AC3 Atmos

1. Select a **48 kHz TrueHD Atmos** track and open **Generate audio track…**.
2. Choose **E-AC3 Atmos** under **Output codec**.
3. Choose an available **Encoder** using the setup below. Pick a bitrate, then click **Apply**.

| Encoder | Setup | Bitrates |
| --- | --- | --- |
| Dolby Encoding Engine (DEE) | Install DEE, place `oadec.exe` in the experimental tools folder, and select `dee.exe` under **Tools → Dolby Encoding Engine (optional)**. MKV Prep uses the installation's `xml_templates/encode_to_atmos_ddp/atmos_mezz_encode_to_atmos_ddp_ec3.xml` template. | 384, 448, 576, 640, 768, or 1024 kbps. **768 kbps** is recommended. |
| [JOCForge](https://github.com/chyinan/JOCForge) | Install `oadec.exe` and `jocforge.exe` in the experimental tools folder. This option is marked **Experimental**. | 1024 kbps. |

With DEE, MKV Prep uses [oadec](https://github.com/blast1see/oadec) to write a temporary Dolby Atmos Master Format (DAMF) master and passes its `.atmos` file straight to DEE. DEE handles its own license checks when it runs. If an encoder is unavailable, the audio dialog shows what is missing. [Dolby Encoding Engine](https://professional.dolby.com/product/media-processing-and-delivery/dee--dolby-encoding-engine/) · [Atmos tool setup](tools/experimental-joc/THIRD-PARTY.txt)

[JOCForge](https://github.com/chyinan/JOCForge) uses a temporary Audio Definition Model (ADM) master and produces a 5.1 carrier with Joint Object Coding (JOC) spatial data. It reports separate progress for loudness measurement and encoding. Recognition of the Atmos objects depends on the playback device, which may play the 5.1 audio alone.

MKV Prep checks the encoded JOC frames, object metadata, and timing before multiplexing, even when final MKV verification is off. Source timing discontinuities can stop the conversion. Uncompressed masters for full-length films can use tens of gigabytes of temporary space on the output volume. Keep the TrueHD source track included if you want both versions.

### Experimental E-AC3 7.1

For a source with eight channels in the standard 7.1 layout, choose **E-AC3** and preserve the source channels and layout. With the optional [md71](https://github.com/HG3112/md71) encoder installed, this enables experimental 7.1 output at 48 kHz and 640, 768, 1024, or 1536 kbps. This is channel-based 7.1 audio. Check playback and channel mapping on your device. [7.1 tool setup](tools/experimental-eac3/THIRD-PARTY.txt)

### Export an Atmos master

Right-click a **48 kHz TrueHD Atmos** source track, choose **Export Atmos master…**, and pick a parent folder. With [oadec](https://github.com/blast1see/oadec) installed, MKV Prep creates a new folder containing the `.atmos`, `.atmos.metadata`, and `.atmos.audio` files. Keep the three files together and open the `.atmos` file in a DAMF-capable encoder. Use **Import file…** to bring the encoded audio back into your project. The exported master starts at zero. Check sync and set **Delay (ms)** if the source track had an offset or the encoder introduced a delay. [Dolby Media Encoder](https://professionalsupport.dolby.com/s/dolby-media-encoder)

## Export a track

Right-click a track and choose **Export track…** to save it as a standalone file in its own format, such as `.srt`, `.sup`, `.thd`, `.eac3`, or `.h265`. Exporting a generated audio track first encodes it with its selected settings. A subtitle export applies the delay from the project. MKV-specific track names, language flags, and audio or video offsets belong to the multiplexing plan. The export appears in **Job queue** and waits its turn if another job is running.

## Verification, progress, and the job queue

| Mode | What MKV Prep checks |
| --- | --- |
| **Full (packet integrity)** | The default. After muxing, MKV Prep compares the retained tracks' compressed packets, order, timing, and available metadata. It also checks the expected chapters and attachments. This rereads the inputs and output, so it can take a while on large files. A direct copy uses a whole-file SHA-256 comparison. |
| **Quick (metadata only)** | Checks structure, expected tracks, codecs, and metadata after muxing. A direct copy gets a file-size check. |
| **None (skip verification)** | Publishes the result after a successful mux or copy. |

Use **Output → Verification** to set the mode for the next job. During a running job, the **Verifying** stage menu lets you switch modes while verification is still pending. Full can be unavailable if disk space is insufficient or a track cannot be matched reliably.

The progress bar and Windows taskbar follow the current stage or step. **Audio steps** expands the checklist for the track being generated. For Atmos, the checklist separates timing, extraction, master preparation, loudness, encoding, and output checks. Estimated remaining time applies to the current step when measurement data is available.

**Job queue** shows jobs from every project. Jobs run one at a time using the track plan captured at confirmation. Use **Review plan** to inspect a job, **Remove pending** to take an unstarted job out of the queue, and **Retry** followed by **Run pending** to rerun a failed or canceled job. **Cancel task** cancels the selected running job. You can also use **Cancel job** in the main window.

If a mux completes but verification finds a discrepancy, MKV Prep keeps the result with an `(unverified)` suffix. **View log** shows the details. A packet number in a verification error identifies a packet's position within a compressed track. The app stages output and temporary audio next to the destination, cleans up incomplete output after failures or cancellation, and reports the staging path if a completed file cannot be moved into place.

Processing runs locally. Tool paths, device profiles, and job logs live under `%LOCALAPPDATA%\MkvPrep`. Pending jobs are kept for the current session. Job logs can include input and output paths.

## Build and test

Install the .NET 10 SDK for Windows x64. The build script uses `%LOCALAPPDATA%\MkvPrepDev\dotnet` if present or looks for `dotnet` on `PATH`. [Get the .NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

Run this command from the repository root in PowerShell.

```powershell
.\build.ps1 -Test -Publish
```

`-Test` runs the integration suite with small, locally generated fixtures. `-Publish` produces the Windows x64 app under `artifacts/MkvPrep-win-x64`. Omit both switches for a build only. You can also run `dotnet build MkvPrep.sln`.

The repository contains the app source and tool setup instructions. For optional audio workflows, obtain the tools and put them under `tools/experimental-eac3` or `tools/experimental-joc` in the checkout. The publish script copies the tools present there alongside the app. [7.1 tool setup](tools/experimental-eac3/THIRD-PARTY.txt) · [Atmos tool setup](tools/experimental-joc/THIRD-PARTY.txt)

The playback test needs VLC x64 and an interactive Windows desktop.

```powershell
dotnet run --project tests/MkvPrep.PreviewTests
```

| Path | Responsibility |
| --- | --- |
| `src/MkvPrep.Core` | Inspects files, builds and validates track plans, generates audio, runs mkvmerge, and verifies output. Maps MKVToolNix tracks to FFprobe streams using the available metadata. An ambiguous mapping stays unresolved. |
| `src/MkvPrep.App` | WPF interface, device profiles, job queue, and LibVLCSharp preview. |
| `tests/MkvPrep.Tests` | Synthetic integration tests for track selection, encoding, attachments, timing, verification, and cancellation. |
| `tests/MkvPrep.PreviewTests` | Desktop playback test for track selection, seeking, and applying subtitle delays. |

## Third-party tools and notices

The app uses MKVToolNix for muxing, FFmpeg and FFprobe for audio and inspection, and VLC through LibVLCSharp for preview. See the included notices for library and artwork credits and the optional encoder directories for their upstream sources and terms. [Third-party notices](licenses/THIRD-PARTY-NOTICES.txt)

Tool references are available for [mkvmerge](https://mkvtoolnix.download/doc/mkvmerge.html), [FFmpeg and FFprobe](https://ffmpeg.org/documentation.html), and [LibVLCSharp](https://docs.videolan.me/libvlcsharp/docs/getting_started.html).
