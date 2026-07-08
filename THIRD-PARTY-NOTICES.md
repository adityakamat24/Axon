# Third-Party Notices

Axon is licensed under the MIT License (see `LICENSE`). Axon also bundles or depends on
third-party software components, each under its own license. This document lists them, grouped
by kind, so their licenses are disclosed alongside Axon's own.

Where a component's license carries additional field-of-use conditions beyond the standard
permissive terms, this document notes that fact and points to the upstream project's own license
file for the exact text; it is not reproduced here.

## NuGet packages

| Package | License | Project |
|---|---|---|
| Anthropic.SDK | MIT | github.com/tghamm/Anthropic.SDK |
| Microsoft.Data.Sqlite | MIT | github.com/dotnet/efcore |
| Microsoft.Extensions.Hosting | MIT | github.com/dotnet/runtime |
| Microsoft.ML.OnnxRuntime | MIT | github.com/microsoft/onnxruntime |
| Microsoft.ML.Tokenizers | MIT | github.com/dotnet/machinelearning |
| Microsoft.NET.Test.Sdk | MIT | github.com/microsoft/vstest |
| Microsoft.Recognizers.Text / .Number / .DateTime | MIT | github.com/microsoft/Recognizers-Text |
| Microsoft.Web.WebView2 | Microsoft WebView2 SDK License (proprietary redistributable) | developer.microsoft.com/microsoft-edge/webview2 |
| ModelContextProtocol.Core | MIT | github.com/modelcontextprotocol/csharp-sdk |
| Moq | BSD 3-Clause | github.com/devlooped/moq |
| NAudio / NAudio.WinMM | MIT | github.com/naudio/NAudio |
| org.k2fsa.sherpa.onnx / .runtime.win-x64 | Apache License 2.0 | github.com/k2-fsa/sherpa-onnx |
| PdfPig | Apache License 2.0 | github.com/UglyToad/PdfPig |
| QRCoder | MIT | github.com/codebude/QRCoder |
| SharpZipLib | MIT | github.com/icsharpcode/SharpZipLib |
| SIPSorcery | BSD 3-Clause, with an additional field-of-use restriction covering Israel and the Occupied Territories (see the project's `LICENSE.md`) | github.com/sipsorcery-org/sipsorcery |
| SkiaSharp / SkiaSharp.Views.WPF | MIT | github.com/mono/SkiaSharp |
| SpotifyAPI.Web | MIT | github.com/JohnnyCrazy/SpotifyAPI-NET |
| System.Security.Cryptography.ProtectedData | MIT | github.com/dotnet/runtime |
| Velopack | MIT | github.com/velopack/velopack |
| Vortice.Direct3D11 / Vortice.DXGI | MIT | github.com/amerkoleci/Vortice.Windows |
| WebPush | Mozilla Public License 2.0 | github.com/web-push-libs/web-push-csharp |
| xunit / xunit.runner.visualstudio | Apache License 2.0 | github.com/xunit/xunit |

Exact versions in use are pinned in each project's `.csproj` file under `src/`.

## Bundled JavaScript assets

Served from `src/Axon.App/Assets/` for the canvas boards and phone companion; no network fetch
required.

| File | Component | License |
|---|---|---|
| `chart.umd.min.js` | Chart.js | MIT |
| `echarts.min.js` | Apache ECharts | Apache License 2.0 |
| `hls.min.js` | hls.js | Apache License 2.0 |

## Local voice and speech models

Downloaded once on first use (or bundled with the install for the wake-word model) into
`%APPDATA%\Axon`; inference runs fully on-device with no data leaving the machine.

| Model | Used for | License | Source |
|---|---|---|---|
| NVIDIA Parakeet TDT 0.6B v2 (int8, packaged by k2-fsa/sherpa-onnx) | On-device speech-to-text (default) | Creative Commons Attribution 4.0 International (CC BY 4.0) | github.com/k2-fsa/sherpa-onnx/releases (asr-models) |
| Kokoro (int8, packaged by k2-fsa/sherpa-onnx) | On-device text-to-speech, primary local voice | Apache License 2.0 | github.com/k2-fsa/sherpa-onnx/releases (tts-models) |
| Piper VITS, `en_US-amy-medium` (packaged by k2-fsa/sherpa-onnx) | On-device text-to-speech, fallback/fastest local voice | MIT (per the voice's model card in rhasspy/piper-voices; see that project for the underlying dataset's own license) | github.com/k2-fsa/sherpa-onnx/releases (tts-models); rhasspy/piper-voices |
| sherpa-onnx streaming Zipformer keyword-spotting model (bundled in `Assets/kws`) | On-device "Hey Axon" wake-word detection | Apache License 2.0 | github.com/k2-fsa/sherpa-onnx |
| all-MiniLM-L6-v2 (ONNX export) | On-device semantic intent matching / embeddings (Tier-1 FastPath, optional) | Apache License 2.0 | huggingface.co/sentence-transformers/all-MiniLM-L6-v2 |

The Parakeet attribution notice required by CC BY 4.0 is also surfaced in-app; see
`src/Axon.Perception/LocalSttService.cs` for the exact text.

## A note on model licenses

Model licenses are independent of the sherpa-onnx (Apache-2.0) or Chart.js/ECharts/hls.js
licenses that package or serve them; each model above is licensed by its original publisher as
noted. If you swap a model (e.g. a different Piper voice or a different local TTS/STT model),
check that model's own license before redistributing a build.
