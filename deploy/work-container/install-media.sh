#!/bin/sh
# Install only checked-in, versioned artifacts. All downloads happen at build time.
set -eu

destination=${1:?installation directory required}
scratch=$(mktemp -d)
trap 'rm -rf "$scratch"' EXIT

download() {
    curl --disable --fail --silent --show-error --location \
        --proto '=https' --proto-redir '=https' --connect-timeout 15 --max-time 300 \
        --output "$2" "$1"
    printf '%s  %s\n' "$3" "$2" | sha256sum -c -
}

if [ "$(uname -m)" != x86_64 ]; then
    echo 'The work media pins require Linux x86_64.' >&2
    exit 1
fi

mkdir -p "$destination/bin" "$destination/voices" "$destination/licenses"
download https://johnvansickle.com/ffmpeg/releases/ffmpeg-7.0.2-amd64-static.tar.xz \
    "$scratch/ffmpeg.tar.xz" abda8d77ce8309141f83ab8edf0596834087c52467f6badf376a6a2a4c87cf67
tar -xJf "$scratch/ffmpeg.tar.xz" -C "$scratch"
ffmpeg_dir="$scratch/ffmpeg-7.0.2-amd64-static"
install -m 0755 "$ffmpeg_dir/ffmpeg" "$ffmpeg_dir/ffprobe" "$destination/bin/"
install -m 0644 "$ffmpeg_dir/GPLv3.txt" "$destination/licenses/ffmpeg-GPLv3.txt"

download https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_linux_x86_64.tar.gz \
    "$scratch/piper.tar.gz" a50cb45f355b7af1f6d758c1b360717877ba0a398cc8cbe6d2a7a3a26e225992
tar -xzf "$scratch/piper.tar.gz" -C "$destination"
ln -s ../piper/piper "$destination/bin/piper"
download https://raw.githubusercontent.com/rhasspy/piper/2023.11.14-2/LICENSE.md \
    "$destination/licenses/piper-LICENSE.md" 4cd71dece7037f1d6d93cce7570c57ab75ea9ac566fd4990be2f3ab08d15b47f

voices=https://huggingface.co/rhasspy/piper-voices/resolve/c6f97394e50f7b497d4c739188a49a0f1b532767
german="$voices/de/de_DE/thorsten/low"
english="$voices/en/en_US/ljspeech/medium"
download "$german/de_DE-thorsten-low.onnx" "$destination/voices/de_DE-thorsten-low.onnx" \
    9ac27fad17cec5c1a791161976a64f026f16fc058b400b1fea62565b8b2cf375
download "$german/de_DE-thorsten-low.onnx.json" "$destination/voices/de_DE-thorsten-low.onnx.json" \
    df38e892ed949f62d0c40978bc666de0b341c5f7921840ae7c72f4df8e8ffa05
download "$german/MODEL_CARD" "$destination/licenses/de_DE-thorsten-low.MODEL_CARD" \
    f09e67d4e0dfcf53df996349fc0219d0dddeab502dc2bd0cf0512c6170bc944d
download "$english/en_US-ljspeech-medium.onnx" "$destination/voices/en_US-ljspeech-medium.onnx" \
    6f52a751e2349abe7a76735eb09dc1875298c77ea2342ffd2fef79ff81b87f22
download "$english/en_US-ljspeech-medium.onnx.json" "$destination/voices/en_US-ljspeech-medium.onnx.json" \
    141d612cc0a95ed7efc1ca936b845c2364967f2e9217c5dbfcf69fc4d6c65860
download "$english/MODEL_CARD" "$destination/licenses/en_US-ljspeech-medium.MODEL_CARD" \
    fbee1529c89d36b3fe76d7e9f3f832dce17f44900a52d76a9bda735654766b4d
