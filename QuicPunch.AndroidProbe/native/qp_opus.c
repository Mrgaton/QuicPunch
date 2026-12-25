// Fixed-signature entry points over the libopus linked into this bridge. The opus_*_ctl functions are variadic, so .NET
// cannot call them directly on every platform. Every handle belongs to one caller at a time.
#include <opus.h>
#include <opus_private.h>
#include <stdlib.h>

#ifdef _WIN32
#define QP_EXPORT __declspec(dllexport)
#else
#define QP_EXPORT __attribute__((visibility("default")))
#endif

#define QP_OPUS_RATE 48000
// More than one second of speech summary never fits in a packet.
#define QP_OPUS_DRED_SAMPLES QP_OPUS_RATE

typedef struct qp_opus_decoder {
    OpusDecoder* audio;
    OpusDREDDecoder* parser;
    OpusDRED* summary;
} qp_opus_decoder;

QP_EXPORT const char* qp_opus_version(void) { return opus_get_version_string(); }

QP_EXPORT OpusEncoder* qp_opus_encoder_create(int channels, int voice) {
    int error;
    OpusEncoder* encoder = opus_encoder_create(QP_OPUS_RATE, channels, voice ? OPUS_APPLICATION_VOIP : OPUS_APPLICATION_AUDIO, &error);
    if (encoder == NULL) return NULL;
    if (opus_encoder_ctl(encoder, OPUS_SET_COMPLEXITY(10)) != OPUS_OK ||
        opus_encoder_ctl(encoder, OPUS_SET_INBAND_FEC(0)) != OPUS_OK ||
        (voice && opus_encoder_ctl(encoder, OPUS_SET_SIGNAL(OPUS_SIGNAL_VOICE)) != OPUS_OK)) {
        opus_encoder_destroy(encoder);
        return NULL;
    }
    return encoder;
}

QP_EXPORT void qp_opus_encoder_destroy(OpusEncoder* encoder) { if (encoder != NULL) opus_encoder_destroy(encoder); }

// bitrate includes the speech summary (DRED), whose length is given in units of 10 ms. celt_only keeps the encoder from
// switching to its hybrid mode, which nearly doubles high-quality voice, when the summary takes part of the bitrate.
QP_EXPORT int qp_opus_encoder_configure(OpusEncoder* encoder, int bitrate, int loss_percent, int dred_10ms, int dtx, int celt_only) {
    int status = opus_encoder_ctl(encoder, OPUS_SET_BITRATE(bitrate));
    if (status == OPUS_OK) status = opus_encoder_ctl(encoder, OPUS_SET_PACKET_LOSS_PERC(loss_percent));
    if (status == OPUS_OK) status = opus_encoder_ctl(encoder, OPUS_SET_DRED_DURATION(dred_10ms));
    if (status == OPUS_OK) status = opus_encoder_ctl(encoder, OPUS_SET_DTX(dtx));
    if (status == OPUS_OK) status = opus_encoder_ctl(encoder, OPUS_SET_FORCE_MODE(celt_only ? MODE_CELT_ONLY : OPUS_AUTO));
    return status;
}

QP_EXPORT int qp_opus_encoder_reset(OpusEncoder* encoder) { return opus_encoder_ctl(encoder, OPUS_RESET_STATE); }

QP_EXPORT int qp_opus_encode(OpusEncoder* encoder, const opus_int16* pcm, int frame_size, unsigned char* data, int capacity) {
    return opus_encode(encoder, pcm, frame_size, data, capacity);
}

QP_EXPORT void qp_opus_decoder_destroy(qp_opus_decoder* decoder) {
    if (decoder == NULL) return;
    if (decoder->summary != NULL) opus_dred_free(decoder->summary);
    if (decoder->parser != NULL) opus_dred_decoder_destroy(decoder->parser);
    if (decoder->audio != NULL) opus_decoder_destroy(decoder->audio);
    free(decoder);
}

// voice adds the neural concealment and the speech summary. Both only model speech, so music keeps the classic concealment.
QP_EXPORT qp_opus_decoder* qp_opus_decoder_create(int channels, int voice) {
    int error;
    qp_opus_decoder* decoder = calloc(1, sizeof(*decoder));
    if (decoder == NULL) return NULL;
    decoder->audio = opus_decoder_create(QP_OPUS_RATE, channels, &error);
    if (voice) {
        decoder->parser = opus_dred_decoder_create(&error);
        decoder->summary = opus_dred_alloc(&error);
    }
    if (decoder->audio == NULL || (voice && (decoder->parser == NULL || decoder->summary == NULL)) ||
        opus_decoder_ctl(decoder->audio, OPUS_SET_COMPLEXITY(voice ? 10 : 0)) != OPUS_OK) {
        qp_opus_decoder_destroy(decoder);
        return NULL;
    }
    return decoder;
}

QP_EXPORT int qp_opus_decoder_reset(qp_opus_decoder* decoder) { return opus_decoder_ctl(decoder->audio, OPUS_RESET_STATE); }

// Without data it conceals frame_size samples. Returns samples per channel or a negative error.
QP_EXPORT int qp_opus_decode(qp_opus_decoder* decoder, const unsigned char* data, int length, opus_int16* pcm, int frame_size) {
    return opus_decode(decoder->audio, length > 0 ? data : NULL, length, pcm, frame_size, 0);
}

// Reads the speech summary of a packet. It covers from *newest to the returned number of samples before the packet.
QP_EXPORT int qp_opus_dred_read(qp_opus_decoder* decoder, const unsigned char* data, int length, int* newest) {
    *newest = 0;
    if (decoder->parser == NULL) return OPUS_UNIMPLEMENTED;
    return opus_dred_parse(decoder->parser, decoder->summary, data, length, QP_OPUS_DRED_SAMPLES, QP_OPUS_RATE, newest, 0);
}

// Rebuilds the frame that starts offset samples before the packet given to qp_opus_dred_read.
QP_EXPORT int qp_opus_dred_decode(qp_opus_decoder* decoder, int offset, opus_int16* pcm, int frame_size) {
    if (decoder->summary == NULL) return OPUS_UNIMPLEMENTED;
    return opus_decoder_dred_decode(decoder->audio, decoder->summary, offset, pcm, frame_size);
}

QP_EXPORT int qp_opus_packet_samples(const unsigned char* data, int length) { return opus_packet_get_nb_samples(data, length, QP_OPUS_RATE); }

// Removes the speech summary and any other padding in place. Returns the new length.
QP_EXPORT int qp_opus_packet_strip(unsigned char* data, int length) { return opus_packet_unpad(data, length); }
