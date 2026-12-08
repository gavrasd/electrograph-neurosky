# <img src="egns-logo.png" width="40" height="40" alt=""> ElectroGraph NeuroSky (EGNS)

[![Release](https://img.shields.io/github/v/release/gavrasd/electrograph_neurosky)](https://github.com/gavrasd/electrograph_neurosky/releases/latest)
[![License](https://img.shields.io/badge/license-MIT-green)](EGNS/Main.resx#L226-L234)
![Platform](https://img.shields.io/badge/platform-Windows-blue)
![EEG](https://img.shields.io/badge/EEG-512%20Hz-purple)
[![Downloads](https://img.shields.io/github/downloads/gavrasd/electrograph_neurosky/total)](https://github.com/gavrasd/electrograph_neurosky/releases)

ElectroGraph NeuroSky is a Windows desktop application for recording and reviewing single-channel EEG from the **NeuroSky MindWave Mobile 2**. It records the raw signal at 512 Hz and can capture webcam video alongside it. During review, you can check whether a spike in the EEG coincided with a blink on camera and inspect the frequency spectrum at that point.

[![EGNS Review window with stacked EEG traces, a spectrogram, and a webcam frame](egns-review.webp)](egns-review.webp)

*The red markers on the raw trace flag detected artifacts. The spectrogram and webcam view on the right show the same recording.*

## Download

[![Download latest release](https://img.shields.io/badge/Download-Latest%20Release-blue?style=for-the-badge&logo=github)](https://github.com/gavrasd/electrograph_neurosky/releases/latest)

ElectroGraph NeuroSky is available for Windows.

Visit the Releases page to download the latest version.

## Build and run

1. On 64-bit Windows, install Visual Studio 2022 with the **.NET desktop development** workload and the **.NET Framework 4.8 targeting pack**.
2. Open [EGNS.sln](EGNS.sln). In Solution Explorer, right-click the solution and choose **Restore NuGet Packages**.
3. Keep the solution platform set to **Any CPU** and press **F5** to build and launch EGNS. Both Debug and Release target x64.

## Record a session

1. Pair the MindWave Mobile 2 with Windows over Bluetooth. Open **Data Acquisition [DAQ]** and click the connection button (signal bars). EGNS scans the available COM ports for headset data.
2. Wait for the raw EEG trace to appear. You can check the waveform, its root mean square (RMS) amplitude, and the headset’s Attention and Meditation scores before recording.
3. Press **▶**, choose a destination for the `.egns` file, and choose whether to include webcam video. If you include video, select a destination for the companion `.avi` file.
4. Press the recording button again to finish. The log shows how many EEG samples were saved.

## Review a recording

Open **Review [REV]** and select an `.egns` file. To include its video, check **Video (.avi)** and select the matching file. Click **Import**, then **▶**. You can review saved sessions without a headset.

- **Inspect the signal.** Seek within 60-second segments and switch between raw ADC counts and microvolts. The 1–48 Hz spectrogram shows how frequency content changes over time. Separate band plots cover delta through gamma, calculated from one-second Hann windows advanced by 16 samples.
- **Compare artifact markers.** REV recalculates events from the raw signal by default. For current recordings, the event source selector also offers the software detections saved during acquisition and the headset’s own blink reports. For older recordings, **TW1SEC Legacy** shows the stored one-second summaries.
- **Export events.** Choose an event source and click **Export CSV** to save that list with each event’s sample index, time, strength, source, signal quality, detector identifier, and timing convention.

[![Six enlarged chart windows showing the raw EEG and the delta, theta, alpha, beta, and gamma bands](egns-chart-windows.webp)](egns-chart-windows.webp)

*Click the raw trace or any band plot to open it in a separate window.*

## Recording format and timing

An `.egns` file is semicolon-delimited text. Each sample row stores the raw EEG value and signal quality. EGNS writes Attention and Meditation on the first sample and every 512 samples thereafter. Version 2 stores artifacts in separate `Event` rows and ends a completed recording with a `#End` row containing the sample count.

EEG time in seconds is the zero-based sample index divided by 512. A software event marks the sample where the detector made its decision. A headset blink report marks the sample at which EGNS received it. Video playback follows the EEG timeline in software, so frame alignment is approximate.

## Project background

I developed EGNS as part of a thesis on frontopolar EEG acquisition and artifact detection. The thesis includes screenshots of DAQ and REV (Figures 5 and 7), the detector design, and results from blink and eyes-closed recordings. [English thesis (PDF)](en_thesis.pdf) · [Hungarian thesis (PDF)](hu_thesis.pdf)

## Acknowledgments

I would like to thank **Dr. Norbert Csík**, Associate Professor, for supervising my thesis. I am also grateful to **Hunor Guba** and **Márk Zoltán Guba** for taking part in the EEG study.

## License

EGNS is released under the MIT License. Copyright © 2026 Dávid Patrik Gávrás. Third-party components have their own license terms. [License text](EGNS/Main.resx#L226-L234)

## Feedback

Your feedback is welcome. If you encounter a bug, have a suggestion, or would like to provide other feedback, please contact: [info@rinf.net](mailto:info@rinf.net).
