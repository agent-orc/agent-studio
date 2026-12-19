# Offline explainer videos in work containers

The work image includes FFmpeg and FFprobe 7.0.2 and Piper 2023.11.14-2
for Linux x86-64. The two voice models are installed under
`$PIPER_VOICES_DIR` (`/opt/agent-media/voices`).

| Language | Model | Sample rate |
| --- | --- | --- |
| German | `de_DE-thorsten-low.onnx` | 16 kHz |
| English (US) | `en_US-ljspeech-medium.onnx` | 22.05 kHz |

The image build downloads the versioned archives and voice files, including
their JSON configurations, and verifies SHA-256 for each file.
The [installer](../../../../deploy/work-container/install-media.sh) records
the pins, including the immutable voice repository revision. Model cards
and license information are available in `/opt/agent-media/licenses`.
Speech synthesis and video encoding run locally without a speech service.

## Render a sample

From a writable project directory in the work container, run:

```sh
sh /opt/agent-media/media-smoke.sh ./explainer-example
```

The example generates two PNGs, synthesizes an English and a German sentence,
renders H.264 video with AAC audio in `explainer-example/explainer.mp4`, and
writes matching WebVTT captions in `explainer-example/explainer.vtt`.
It verifies the media duration and cue timing and decodes the final video.

For a custom slide, put a PNG named `slide.png` in your project directory
and synthesize a sentence using either model:

```sh
printf '%s\n' 'A language model predicts the next token.' |
  piper --model "$PIPER_VOICES_DIR/en_US-ljspeech-medium.onnx" --output_file slide.wav
ffmpeg -y -loop 1 -framerate 25 -i slide.png -i slide.wav \
  -vf 'scale=trunc(iw/2)*2:trunc(ih/2)*2' -c:v libx264 -pix_fmt yuv420p \
  -c:a aac -shortest slide.mp4
ffprobe -v error -show_entries format=duration -of default=nw=1:nk=1 slide.mp4
```

Use the German model path for German text. For multiple slides, use a
consistent resolution, frame rate and audio sample rate, and generate caption
times cumulatively from each rendered slide duration. The
[example script](../../../../deploy/work-container/media-smoke.sh) shows
how to align each narration with a video frame boundary, pad the audio,
concatenate the clips and write WebVTT cues.

## Image gate and size

Before approving a rollout, the operator runs the following command from
the repository root of the candidate revision on a build host with access
to Docker and Buildx:

```sh
bash deploy/work-container/media-image.test.sh
```

This builds the original `work-base` stage and the media-enabled final
image from the same checkout. It runs the smoke test as UID 10001 with
networking disabled and prints both uncompressed image sizes and their
difference in bytes. Record the three size values and the successful smoke
test output in the rollout evidence. A failed check exits with a nonzero
status and must be resolved before rollout. Temporary image tags are
removed on exit.

The final Dockerfile stage also runs the smoke test with networking disabled,
so the existing release image build fails if rendering fails. Rollout to the
work hosts requires the owner's deployment decision.
