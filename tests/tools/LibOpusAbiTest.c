#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <string.h>
#include "opus.h"

typedef const char *(__cdecl *version_fn)(void);
typedef OpusEncoder *(__cdecl *encoder_create_fn)(opus_int32, int, int, int *);
typedef void (__cdecl *encoder_destroy_fn)(OpusEncoder *);
typedef int (__cdecl *encode_fn)(OpusEncoder *, const opus_int16 *, int, unsigned char *, opus_int32);
typedef int (__cdecl *encoder_ctl_fn)(OpusEncoder *, int, ...);
typedef OpusDecoder *(__cdecl *decoder_create_fn)(opus_int32, int, int *);
typedef void (__cdecl *decoder_destroy_fn)(OpusDecoder *);
typedef int (__cdecl *decode_fn)(OpusDecoder *, const unsigned char *, opus_int32, opus_int16 *, int, int);
typedef int (__cdecl *decoder_ctl_fn)(OpusDecoder *, int, ...);
typedef int (__cdecl *packet_samples_fn)(const unsigned char *, opus_int32, opus_int32);

#define REQUIRE(condition, message) do { if (!(condition)) { \
    fprintf(stderr, "%s (line %d)\n", message, __LINE__); goto cleanup; } } while (0)
#define LOAD(name, type) type name = (type)GetProcAddress(module, #name)

int wmain(int argc, wchar_t **argv)
{
    HMODULE module;
    OpusEncoder *encoders[2] = {NULL, NULL};
    OpusDecoder *decoders[2] = {NULL, NULL};
    unsigned char packets[2][4000];
    opus_int16 input[960 * 2], output[2][960 * 2];
    int status = 1, error = OPUS_OK, lookahead[2] = {0, 0};
    int length[2], frames, lane, i, value;
    uint32_t hash = 2166136261u;
    int64_t energy = 0;
    if (argc != 2) { fprintf(stderr, "Usage: LibOpusAbiTest.exe absolute-dll-path\n"); return 2; }
    module = LoadLibraryExW(argv[1], NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (module == NULL) { fprintf(stderr, "LoadLibraryExW failed: %lu\n", GetLastError()); return 3; }
    LOAD(opus_get_version_string, version_fn);
    LOAD(opus_encoder_create, encoder_create_fn);
    LOAD(opus_encoder_destroy, encoder_destroy_fn);
    LOAD(opus_encode, encode_fn);
    LOAD(opus_encoder_ctl, encoder_ctl_fn);
    LOAD(opus_decoder_create, decoder_create_fn);
    LOAD(opus_decoder_destroy, decoder_destroy_fn);
    LOAD(opus_decode, decode_fn);
    LOAD(opus_decoder_ctl, decoder_ctl_fn);
    LOAD(opus_packet_get_nb_samples, packet_samples_fn);
    REQUIRE(opus_get_version_string && opus_encoder_create && opus_encoder_destroy &&
        opus_encode && opus_encoder_ctl && opus_decoder_create && opus_decoder_destroy &&
        opus_decode && opus_decoder_ctl && opus_packet_get_nb_samples, "Missing exported ABI");
    REQUIRE(strcmp(opus_get_version_string(), "libopus 1.5.2") == 0, "Wrong Opus version");
    for (lane = 0; lane < 2; ++lane) {
        encoders[lane] = opus_encoder_create(48000, 2, OPUS_APPLICATION_AUDIO, &error);
        REQUIRE(encoders[lane] != NULL && error == OPUS_OK, "Encoder create failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_SET_BITRATE(192000)) == OPUS_OK, "Bitrate ctl failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_SET_INBAND_FEC(0)) == OPUS_OK, "FEC ctl failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_SET_DTX(0)) == OPUS_OK, "DTX ctl failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_GET_APPLICATION(&value)) == OPUS_OK &&
            value == OPUS_APPLICATION_AUDIO, "Application readback failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_GET_BITRATE(&value)) == OPUS_OK &&
            value == 192000, "Bitrate readback failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_GET_INBAND_FEC(&value)) == OPUS_OK &&
            value == 0, "FEC readback failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_GET_DTX(&value)) == OPUS_OK &&
            value == 0, "DTX readback failed");
        REQUIRE(opus_encoder_ctl(encoders[lane], OPUS_GET_LOOKAHEAD(&lookahead[lane])) == OPUS_OK &&
            lookahead[lane] > 0 && lookahead[lane] < 960, "Configured lookahead query failed");
        decoders[lane] = opus_decoder_create(48000, 2, &error);
        REQUIRE(decoders[lane] != NULL && error == OPUS_OK, "Decoder create failed");
    }
    REQUIRE(lookahead[0] == lookahead[1], "Lookahead is not deterministic");
    /* No encoder mutation after configuration: two independent immutable sessions. */
    for (frames = 0; frames < 12; ++frames) {
        for (i = 0; i < 960; ++i) {
            int sample = ((frames * 960 + i) % 192 - 96) * 200;
            input[2 * i] = (opus_int16)sample;
            input[2 * i + 1] = (opus_int16)(-sample / 2);
        }
        for (lane = 0; lane < 2; ++lane) {
            length[lane] = opus_encode(encoders[lane], input, 960, packets[lane], sizeof(packets[lane]));
            REQUIRE(length[lane] > 0 && length[lane] <= 1275, "Encode failed or oversized packet");
            REQUIRE(opus_packet_get_nb_samples(packets[lane], length[lane], 48000) == 960,
                "Packet duration is not 960 samples");
            REQUIRE(opus_decode(decoders[lane], packets[lane], length[lane], output[lane], 960, 0) == 960,
                "Decode failed or wrong sample count");
            REQUIRE(opus_decoder_ctl(decoders[lane], OPUS_GET_LAST_PACKET_DURATION(&value)) == OPUS_OK &&
                value == 960, "Decoder ctl duration mismatch");
        }
        REQUIRE(length[0] == length[1] && memcmp(packets[0], packets[1], (size_t)length[0]) == 0,
            "Independent encoders produced different packets");
        REQUIRE(memcmp(output[0], output[1], sizeof(output[0])) == 0, "Decode is not deterministic");
        for (i = 0; i < length[0]; ++i) { hash = (hash ^ packets[0][i]) * 16777619u; }
        for (i = 0; i < 960 * 2; ++i) { energy += (int64_t)output[0][i] * output[0][i]; }
    }
    REQUIRE(energy > 0, "Decoded signal is silent");
    printf("{\"passed\":true,\"version\":\"libopus 1.5.2\",\"sample_rate\":48000,"
        "\"channels\":2,\"frame_samples\":960,\"application\":\"audio\",\"bitrate\":192000,"
        "\"fec\":0,\"dtx\":0,\"lookahead\":%d,\"frames\":12,\"deterministic\":true,"
        "\"packet_fnv1a32\":\"%08x\",\"decoded_energy\":%lld}\n", lookahead[0], hash, (long long)energy);
    status = 0;
cleanup:
    for (lane = 0; lane < 2; ++lane) {
        if (encoders[lane] != NULL && opus_encoder_destroy != NULL) { opus_encoder_destroy(encoders[lane]); }
        if (decoders[lane] != NULL && opus_decoder_destroy != NULL) { opus_decoder_destroy(decoders[lane]); }
    }
    FreeLibrary(module);
    return status;
}
