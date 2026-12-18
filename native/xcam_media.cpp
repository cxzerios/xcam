// FFmpeg recording and audio playback for XCam. Parameter-set extraction and
// camera codec mappings adapted from Xiaomi Camera Viewer (MIT); see notices.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mmsystem.h>
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <memory>
#include <stdexcept>
#include <string>
#include <vector>
extern "C" {
#include <libavcodec/avcodec.h>
#include <libavformat/avformat.h>
#include <libavutil/channel_layout.h>
#include <libswresample/swresample.h>
}
namespace {
void check(int result, const char* operation) {
    if (result >= 0) return;
    char error[AV_ERROR_MAX_STRING_SIZE]; av_strerror(result, error, sizeof(error));
    throw std::runtime_error(std::string(operation) + ": " + error);
}
void errorText(const char* message, char* output, int capacity) {
    if (!output || capacity <= 0) return;
    size_t length = std::min(strlen(message), size_t(capacity - 1));
    memcpy(output, message, length); output[length] = 0;
}
AVCodecID audioId(int codec) {
    switch (codec) {
        case 3: return AV_CODEC_ID_PCM_ALAW; case 4: return AV_CODEC_ID_OPUS;
        case 5: return AV_CODEC_ID_PCM_S16LE; case 6: return AV_CODEC_ID_PCM_MULAW;
        default: return AV_CODEC_ID_NONE;
    }
}
std::vector<uint8_t> opusHeader(int rate) {
    std::vector<uint8_t> bytes{'O','p','u','s','H','e','a','d',1,1,0,0};
    for (int i = 0; i < 4; i++) bytes.push_back(uint8_t(uint32_t(rate) >> (i * 8)));
    bytes.insert(bytes.end(), {0,0,0}); return bytes;
}
void extra(uint8_t*& target, int& length, const std::vector<uint8_t>& bytes) {
    if (bytes.empty()) throw std::runtime_error("The opening keyframe has no codec parameters. Try recording again at the next keyframe.");
    target = static_cast<uint8_t*>(av_mallocz(bytes.size() + AV_INPUT_BUFFER_PADDING_SIZE));
    if (!target) throw std::bad_alloc();
    memcpy(target, bytes.data(), bytes.size()); length = int(bytes.size());
}
std::vector<uint8_t> parameterSets(const uint8_t* data, int length, int codec) {
    std::vector<std::pair<int,int>> units;
    int previous = -1;
    for (int i = 0; i + 2 < length; i++) {
        if (data[i] || data[i + 1]) continue;
        int payload = data[i + 2] == 1 ? i + 3 : i + 3 < length && !data[i + 2] && data[i + 3] == 1 ? i + 4 : -1;
        if (payload < 0) continue;
        if (previous >= 0) units.emplace_back(previous, i);
        previous = payload; i = payload - 1;
    }
    if (previous >= 0) units.emplace_back(previous, length);
    std::vector<uint8_t> result;
    for (auto unit : units) {
        if (unit.first >= unit.second) continue;
        int type = codec == 2 ? (data[unit.first] >> 1) & 63 : data[unit.first] & 31;
        bool wanted = codec == 2 ? type == 32 || type == 33 || type == 34 : type == 7 || type == 8;
        if (wanted) { result.insert(result.end(), {0,0,0,1}); result.insert(result.end(), data + unit.first, data + unit.second); }
    }
    return result;
}
}

class CameraRecorder {
    AVFormatContext* format = nullptr;
    AVStream* video = nullptr;
    AVStream* audio = nullptr;
    int64_t firstPts = -1, lastVideo = -1, lastAudio = -1;
    bool header = false;
public:
    ~CameraRecorder() { finish(); }
    void open(const char* path, int codec, int width, int height, const uint8_t* data, int length, int audioCodec, int rate) {
        if (!path || !data || length <= 0 || width <= 0 || height <= 0 || (codec != 1 && codec != 2)) throw std::runtime_error("Invalid recording parameters.");
        check(avformat_alloc_output_context2(&format, nullptr, "matroska", path), "Creating recording");
        video = avformat_new_stream(format, nullptr); if (!video) throw std::bad_alloc();
        video->time_base = {1,1000};
        auto* parameters = video->codecpar;
        parameters->codec_type = AVMEDIA_TYPE_VIDEO; parameters->codec_id = codec == 2 ? AV_CODEC_ID_HEVC : AV_CODEC_ID_H264;
        parameters->width = width; parameters->height = height;
        extra(parameters->extradata, parameters->extradata_size, parameterSets(data, length, codec));
        if (audioId(audioCodec) != AV_CODEC_ID_NONE) {
            audio = avformat_new_stream(format, nullptr); if (!audio) throw std::bad_alloc();
            audio->time_base = {1,1000};
            auto* a = audio->codecpar; a->codec_type = AVMEDIA_TYPE_AUDIO; a->codec_id = audioId(audioCodec);
            a->sample_rate = audioCodec == 4 ? 48000 : rate > 0 ? rate : 8000;
            av_channel_layout_default(&a->ch_layout, 1);
            if (audioCodec == 4) extra(a->extradata, a->extradata_size, opusHeader(rate > 0 ? rate : 48000));
            else a->bits_per_coded_sample = audioCodec == 5 ? 16 : 8;
        }
        check(avio_open(&format->pb, path, AVIO_FLAG_WRITE), "Opening recording file");
        check(avformat_write_header(format, nullptr), "Writing recording header"); header = true;
    }
    void push(const uint8_t* bytes, int length, int kind, int64_t pts, bool key) {
        AVStream* stream = kind == 1 ? video : audio;
        if (!stream || !header || length <= 0) return;
        if (firstPts < 0) { if (kind != 1) return; firstPts = pts; }
        if (pts < firstPts) return;
        int64_t& last = kind == 1 ? lastVideo : lastAudio;
        int64_t relative = std::max(pts - firstPts, last + 1);
        AVPacket* packet = av_packet_alloc(); if (!packet) throw std::bad_alloc();
        try {
            check(av_new_packet(packet, length), "Allocating recording packet"); memcpy(packet->data, bytes, length);
            packet->stream_index = stream->index;
            packet->pts = packet->dts = av_rescale_q(relative, {1,1000}, stream->time_base);
            if (key || kind == 2) packet->flags |= AV_PKT_FLAG_KEY;
            check(av_interleaved_write_frame(format, packet), "Writing recording packet"); last = relative;
        } catch (...) { av_packet_free(&packet); throw; }
        av_packet_free(&packet);
    }
    int finish() {
        int result = 0;
        if (format) {
            if (header) result = av_write_trailer(format);
            if (format->pb) { int closed = avio_closep(&format->pb); if (result >= 0) result = closed; }
            avformat_free_context(format); format = nullptr; header = false;
        }
        return result;
    }
};

class CameraAudio {
    struct Buffer { WAVEHDR header{}; std::vector<int16_t> samples; };
    AVCodecContext* decoder = nullptr;
    AVFrame* frame = nullptr;
    AVPacket* packet = nullptr;
    SwrContext* resampler = nullptr;
    HWAVEOUT output = nullptr;
    std::vector<std::unique_ptr<Buffer>> queued;
    bool audible = false;
public:
    ~CameraAudio() {
        if (output) { waveOutReset(output); for (auto& b : queued) waveOutUnprepareHeader(output, &b->header, sizeof(WAVEHDR)); queued.clear(); waveOutClose(output); }
        swr_free(&resampler); av_frame_free(&frame); av_packet_free(&packet); avcodec_free_context(&decoder);
    }
    void open(int codec, int rate, bool play) {
        audible = play;
        const AVCodec* implementation = avcodec_find_decoder(audioId(codec));
        if (!implementation) throw std::runtime_error("This camera's audio codec is not supported.");
        decoder = avcodec_alloc_context3(implementation); if (!decoder) throw std::bad_alloc();
        av_channel_layout_default(&decoder->ch_layout, 1);
        decoder->sample_rate = codec == 4 ? 48000 : rate > 0 ? rate : 8000;
        if (codec == 4) extra(decoder->extradata, decoder->extradata_size, opusHeader(rate > 0 ? rate : 48000));
        check(avcodec_open2(decoder, implementation, nullptr), "Opening audio decoder");
        packet = av_packet_alloc(); frame = av_frame_alloc(); if (!packet || !frame) throw std::bad_alloc();
        if (play) {
            WAVEFORMATEX format{}; format.wFormatTag = WAVE_FORMAT_PCM; format.nChannels = 1;
            format.nSamplesPerSec = 48000; format.wBitsPerSample = 16; format.nBlockAlign = 2; format.nAvgBytesPerSec = 96000;
            if (waveOutOpen(&output, WAVE_MAPPER, &format, 0, 0, CALLBACK_NULL) != MMSYSERR_NOERROR)
                throw std::runtime_error("Windows could not open an audio output device.");
        }
    }
    int drain() {
        int count = 0;
        for (;;) {
            int rc = avcodec_receive_frame(decoder, frame);
            if (rc == AVERROR(EAGAIN) || rc == AVERROR_EOF) return count;
            check(rc, "Decoding camera audio");
            if (!resampler) {
                AVChannelLayout mono; av_channel_layout_default(&mono, 1);
                int rate = frame->sample_rate > 0 ? frame->sample_rate : decoder->sample_rate;
                check(swr_alloc_set_opts2(&resampler, &mono, AV_SAMPLE_FMT_S16, 48000, &frame->ch_layout, static_cast<AVSampleFormat>(frame->format), rate, 0, nullptr), "Preparing camera audio");
                check(swr_init(resampler), "Starting camera audio conversion");
                av_channel_layout_uninit(&mono);
            }
            auto buffer = std::make_unique<Buffer>();
            int capacity = int(av_rescale_rnd(swr_get_delay(resampler, decoder->sample_rate) + frame->nb_samples, 48000, decoder->sample_rate, AV_ROUND_UP));
            if (capacity <= 0 || capacity > 480000) throw std::runtime_error("Invalid camera audio frame size.");
            buffer->samples.resize(capacity);
            uint8_t* destination = reinterpret_cast<uint8_t*>(buffer->samples.data());
            int samples = swr_convert(resampler, &destination, capacity, const_cast<const uint8_t**>(frame->extended_data), frame->nb_samples);
            check(samples, "Converting camera audio"); count += samples;
            if (!audible || samples == 0) continue;
            for (auto it = queued.begin(); it != queued.end();) {
                if ((*it)->header.dwFlags & WHDR_DONE) { waveOutUnprepareHeader(output, &(*it)->header, sizeof(WAVEHDR)); it = queued.erase(it); }
                else ++it;
            }
            if (queued.size() >= 8) continue; // bound latency when the UI or output stalls
            buffer->header.lpData = reinterpret_cast<LPSTR>(buffer->samples.data());
            buffer->header.dwBufferLength = DWORD(samples * 2);
            if (waveOutPrepareHeader(output, &buffer->header, sizeof(WAVEHDR)) != MMSYSERR_NOERROR) throw std::runtime_error("Windows could not prepare audio playback.");
            if (waveOutWrite(output, &buffer->header, sizeof(WAVEHDR)) != MMSYSERR_NOERROR) { waveOutUnprepareHeader(output, &buffer->header, sizeof(WAVEHDR)); throw std::runtime_error("Windows could not play camera audio."); }
            queued.push_back(std::move(buffer));
        }
    }
    int push(const uint8_t* bytes, int length) {
        if (!bytes || length <= 0 || length > 1024 * 1024) return 0;
        av_packet_unref(packet); check(av_new_packet(packet, length), "Reading camera audio"); memcpy(packet->data, bytes, length);
        int result = avcodec_send_packet(decoder, packet), count = 0;
        if (result == AVERROR(EAGAIN)) { count += drain(); result = avcodec_send_packet(decoder, packet); }
        if (result == AVERROR_INVALIDDATA) return count;
        check(result, "Reading camera audio"); return count + drain();
    }
};

#define API extern "C" __declspec(dllexport)
API void* xcr_open(const char* path, int codec, int width, int height, const uint8_t* data, int length, int audioCodec, int rate, char* error, int capacity) {
    auto* recorder = new CameraRecorder();
    try { recorder->open(path, codec, width, height, data, length, audioCodec, rate); return recorder; }
    catch (const std::exception& e) { errorText(e.what(), error, capacity); delete recorder; return nullptr; }
    catch (...) { errorText("Unexpected recording error.", error, capacity); delete recorder; return nullptr; }
}
API int xcr_push(CameraRecorder* recorder, const uint8_t* data, int length, int kind, int64_t pts, int key, char* error, int capacity) {
    if (!recorder) return -1;
    try { recorder->push(data, length, kind, pts, key != 0); return 0; }
    catch (const std::exception& e) { errorText(e.what(), error, capacity); return -1; }
    catch (...) { errorText("Unexpected recording write error.", error, capacity); return -1; }
}
API int xcr_close(CameraRecorder* recorder, char* error, int capacity) {
    if (!recorder) return 0;
    int result = recorder->finish(); delete recorder;
    if (result < 0) errorText("The recording could not be finalized. Check free disk space.", error, capacity);
    return result;
}
API int xcr_probe(const char* path, int* width, int* height, int* audioTracks, char* error, int capacity) {
    AVFormatContext* format = nullptr;
    try {
        check(avformat_open_input(&format, path, nullptr, nullptr), "Opening recorded file");
        check(avformat_find_stream_info(format, nullptr), "Reading recorded file");
        int videos = 0; *audioTracks = 0;
        for (unsigned i = 0; i < format->nb_streams; i++) {
            auto* p = format->streams[i]->codecpar;
            if (p->codec_type == AVMEDIA_TYPE_VIDEO) { *width = p->width; *height = p->height; videos++; }
            if (p->codec_type == AVMEDIA_TYPE_AUDIO) (*audioTracks)++;
        }
        avformat_close_input(&format); return videos;
    } catch (const std::exception& e) { errorText(e.what(), error, capacity); avformat_close_input(&format); return -1; }
}
API void* xca_create(int codec, int rate, int play, char* error, int capacity) {
    auto* audio = new CameraAudio();
    try { audio->open(codec, rate, play != 0); return audio; }
    catch (const std::exception& e) { errorText(e.what(), error, capacity); delete audio; return nullptr; }
    catch (...) { errorText("Unexpected audio output error.", error, capacity); delete audio; return nullptr; }
}
API int xca_push(CameraAudio* audio, const uint8_t* data, int length, char* error, int capacity) {
    if (!audio) return -1;
    try { return audio->push(data, length); }
    catch (const std::exception& e) { errorText(e.what(), error, capacity); return -1; }
    catch (...) { errorText("Unexpected camera audio error.", error, capacity); return -1; }
}
API void xca_destroy(CameraAudio* audio) { delete audio; }
