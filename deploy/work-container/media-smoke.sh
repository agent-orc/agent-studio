#!/bin/sh
# Render two narrated slides and verify their video, audio and caption timing.
set -eu
export LC_ALL=C

output=${1:?output directory required}
voices=${PIPER_VOICES_DIR:-/opt/agent-media/voices}
mkdir -p "$output"
cd "$output"

english='A language model predicts the next token.'
german='Das Modell lernt aus vielen Daten.'

ffmpeg -v error -y -f lavfi -i color=c=blue:s=320x240 -frames:v 1 -threads 1 english.png
ffmpeg -v error -y -f lavfi -i color=c=green:s=320x240 -frames:v 1 -threads 1 german.png
printf '%s\n' "$english" | piper --model "$voices/en_US-ljspeech-medium.onnx" --output_file english.wav
printf '%s\n' "$german" | piper --model "$voices/de_DE-thorsten-low.onnx" --output_file german.wav

duration() {
    ffprobe -v error -show_entries format=duration -of default=nw=1:nk=1 "$1"
}

# Round each narration up to a whole video frame (25 fps). Pad the audio to
# that boundary so the next slide and caption begin after the full sentence.
slide_ms() {
    seconds=$(duration "$1")
    awk -v seconds="$seconds" 'BEGIN {
        if (seconds <= 0 || seconds > 30) exit 1
        frames = int(seconds * 25)
        if (frames / 25 < seconds) frames++
        print frames * 40
    }'
}

render_slide() {
    seconds=$(awk -v ms="$2" 'BEGIN {printf "%.3f", ms / 1000}')
    ffmpeg -v error -y -loop 1 -framerate 25 -i "$1.png" -i "$1.wav" \
        -af apad -t "$seconds" -c:v libx264 -pix_fmt yuv420p -threads 2 \
        -c:a aac -ar 48000 -ac 1 "$1.mp4"
}

first=$(slide_ms english.wav)
second=$(slide_ms german.wav)
total=$((first + second))
render_slide english "$first"
render_slide german "$second"
printf "file 'english.mp4'\nfile 'german.mp4'\n" > slides.txt
ffmpeg -v error -y -f concat -safe 1 -i slides.txt -c copy -movflags +faststart explainer.mp4

timestamp() {
    awk -v ms="$1" 'BEGIN {
        printf "%02d:%02d:%02d.%03d", int(ms / 3600000), int(ms / 60000) % 60, int(ms / 1000) % 60, ms % 1000
    }'
}

printf 'WEBVTT\n\n%s --> %s\n%s\n\n%s --> %s\n%s\n' \
    "$(timestamp 0)" "$(timestamp "$first")" "$english" \
    "$(timestamp "$first")" "$(timestamp "$total")" "$german" > explainer.vtt

# Probe and decode the real artifacts, including both WebVTT cues.
test "$(ffprobe -v error -select_streams v:0 -show_entries stream=codec_name -of csv=p=0 explainer.mp4)" = h264
test "$(ffprobe -v error -select_streams a:0 -show_entries stream=codec_name -of csv=p=0 explainer.mp4)" = aac
actual=$(duration explainer.mp4)
awk -v actual="$actual" -v expected="$total" 'BEGIN {
    difference = actual - expected / 1000
    if (difference < -0.10 || difference > 0.10) exit 1
}'
ffprobe -v error -select_streams s:0 -show_entries packet=pts_time,duration_time -of csv=p=0 explainer.vtt |
    awk -F, -v first="$first" -v second="$second" '
        NR == 1 {if ($1 != 0 || sprintf("%.0f", $2 * 1000) != first) exit 1}
        NR == 2 {if (sprintf("%.0f", $1 * 1000) != first || sprintf("%.0f", $2 * 1000) != second) exit 1}
        END {if (NR != 2) exit 1}
    '
# Decode the full media to catch corrupt packets.
ffmpeg -v error -xerror -i explainer.mp4 -f null -
printf 'Rendered explainer.mp4 (%s seconds, expected %s ms) and explainer.vtt (2 cues).\n' "$actual" "$total"
