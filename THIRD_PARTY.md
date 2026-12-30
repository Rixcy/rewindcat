# Software packaged with Rewind Cat

The editor adapts [CleanCut](https://github.com/Rixcy/CleanCut/tree/fd613d32b78426b6f40502a5450cbabe5ac4c5cb)
by Rixcy (MIT). Rewind Cat uses its Svelte timeline, playback, gestures and
tests with native Mac and Windows file handling and a .NET media renderer.
See CleanCut.txt, Svelte.md, Lucide.txt, esm-env.txt and devalue.txt in the
installed Licenses folder.

Rewind Cat invokes FFmpeg and ffprobe as separate programs. Run `ffmpeg -buildconf`
for the configuration. The unmodified builds, sources and build instructions are at:

- macOS: [aidevs-pt/ffmpeg-builds v9.1-1](https://github.com/aidevs-pt/ffmpeg-builds/releases/tag/v9.1-1), GPL v2 or later. The release includes the sources, build script and checksums. See BUILD.txt and licenses/.
- Windows: [Gyan FFmpeg 9.1 Essentials](https://github.com/GyanD/codexffmpeg/releases/tag/9.1), GPL v3. See FFmpeg.txt and [the build information and sources](https://www.gyan.dev/ffmpeg/builds/).

Speech recognition uses [Whisper.net](https://github.com/sandrohanea/whisper.net),
[whisper.cpp](https://github.com/ggml-org/whisper.cpp) and [OpenAI Whisper](https://github.com/openai/whisper)
base.en weights, quantized as [ggml-base.en-q5_1](https://huggingface.co/ggerganov/whisper.cpp).
[Silero VAD](https://github.com/snakers4/silero-vad) detects speech using the
[GGML v6.2.0 weights](https://huggingface.co/ggml-org/whisper-vad).
The runtime is Microsoft .NET. On Windows, Rewind Cat uses NAudio and the Microsoft
WebView2 SDK. The web fonts are Inter and JetBrains Mono. Their licenses and
notices are included alongside this file. The Visual C++ redistributable included
in Windows Setup is licensed separately by Microsoft.
