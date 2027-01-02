"""Reproducible MediaCodec selection, low-latency DXGI polling and NVENC rate patches.

FFmpeg n8.1.3 exposes codec_name for encoders but not decoders. Selecting the
component explicitly prevents a software MediaCodec from being labelled hardware.
"""
import pathlib
import subprocess
import sys

root = pathlib.Path(sys.argv[1])
texts = {}

def replace(file, old, new):
    # Always start from the pinned commit, so a cached tree with older patches gives the same result.
    if file not in texts:
        texts[file] = subprocess.run(['git', '-C', str(root), 'show', 'HEAD:' + file], check=True, capture_output=True).stdout.decode() \
            if (root / '.git').exists() else (root / file).read_text()
    if texts[file].count(old) != 1:
        raise RuntimeError(f"Unexpected pinned FFmpeg source: {file}")
    texts[file] = texts[file].replace(old, new)

replace('libavcodec/mediacodecdec.c', '    int delay_flush;\n', '    int delay_flush;\n    char *component_name;\n')
replace('libavcodec/mediacodecdec.c', '    s->ctx->delay_flush = s->delay_flush;', '    s->ctx->component_name = s->component_name;\n    s->ctx->delay_flush = s->delay_flush;')
replace('libavcodec/mediacodecdec.c', 'static const AVOption ff_mediacodec_vdec_options[] = {', 'static const AVOption ff_mediacodec_vdec_options[] = {\n    { "codec_name", "Explicit decoder component", OFFSET(component_name), AV_OPT_TYPE_STRING, {0}, 0, 0, VD },')
replace('libavcodec/mediacodecdec_common.h', '    char *codec_name;', '    char *codec_name;\n    const char *component_name; /* borrowed from parent AVCodecContext */')
replace('libavcodec/mediacodecdec_common.c', '    s->codec_name = ff_AMediaCodecList_getCodecNameByType(mime, profile, 0, avctx);', '    s->codec_name = s->component_name ? av_strdup(s->component_name) : ff_AMediaCodecList_getCodecNameByType(mime, profile, 0, avctx);')

replace('libavcodec/mediacodecdec.c', '    char *component_name;\n', '    char *component_name;\n    int low_latency;\n')
replace('libavcodec/mediacodecdec.c', '    s->ctx->delay_flush = s->delay_flush;', '    s->ctx->delay_flush = s->delay_flush;\n    s->ctx->low_latency = s->low_latency;')
replace('libavcodec/mediacodecdec.c', '    { "codec_name", "Explicit decoder component", OFFSET(component_name), AV_OPT_TYPE_STRING, {0}, 0, 0, VD },', '    { "codec_name", "Explicit decoder component", OFFSET(component_name), AV_OPT_TYPE_STRING, {0}, 0, 0, VD },\n    { "low_latency", "Enable low latency decoding", OFFSET(low_latency), AV_OPT_TYPE_BOOL, {.i64 = 0}, 0, 1, VD },')
replace('libavcodec/mediacodecdec_common.h', '    const char *component_name; /* borrowed from parent AVCodecContext */', '    const char *component_name; /* borrowed from parent AVCodecContext */\n    int low_latency;')
replace('libavcodec/mediacodecdec_common.c', '    status = ff_AMediaCodec_configure(s->codec, format, s->surface, NULL, 0);', '    if (s->low_latency && avctx->codec_type == AVMEDIA_TYPE_VIDEO)\n        ff_AMediaFormat_setInt32(format, "low-latency", 1);\n    status = ff_AMediaCodec_configure(s->codec, format, s->surface, NULL, 0);')

# QuicNet's surface encoder has no AVFrame on which to set an I-frame request.
replace('libavcodec/mediacodec_wrapper.h', '    int (*signalEndOfInputStream)(FFAMediaCodec *);', '''    int (*signalEndOfInputStream)(FFAMediaCodec *);
    int (*requestSyncFrame)(FFAMediaCodec *);''')
replace('libavcodec/mediacodec_wrapper.c', '    jmethodID signal_end_of_input_stream_id;', '''    jmethodID signal_end_of_input_stream_id;
    jmethodID set_parameters_id;
    jclass bundle_class;
    jmethodID bundle_init_id;
    jmethodID bundle_put_int_id;''')
replace('libavcodec/mediacodec_wrapper.c', '    { "android/media/MediaCodec$BufferInfo", NULL, NULL, FF_JNI_CLASS, OFFSET(mediainfo_class), 1 },', '''        { "android/media/MediaCodec", "setParameters", "(Landroid/os/Bundle;)V", FF_JNI_METHOD, OFFSET(set_parameters_id), 1 },
    { "android/os/Bundle", NULL, NULL, FF_JNI_CLASS, OFFSET(bundle_class), 1 },
        { "android/os/Bundle", "<init>", "()V", FF_JNI_METHOD, OFFSET(bundle_init_id), 1 },
        { "android/os/Bundle", "putInt", "(Ljava/lang/String;I)V", FF_JNI_METHOD, OFFSET(bundle_put_int_id), 1 },

    { "android/media/MediaCodec$BufferInfo", NULL, NULL, FF_JNI_CLASS, OFFSET(mediainfo_class), 1 },''')
replace('libavcodec/mediacodec_wrapper.c', 'static const FFAMediaCodec media_codec_jni = {', '''static int mediacodec_jni_requestSyncFrame(FFAMediaCodec *ctx)
{
    FFAMediaCodecJni *codec = (FFAMediaCodecJni *)ctx;
    JNIEnv *env = NULL;
    jobject bundle = NULL;
    jstring key = NULL;
    int ret = AVERROR_EXTERNAL;

    JNI_GET_ENV_OR_RETURN(env, codec, AVERROR_EXTERNAL);
    bundle = (*env)->NewObject(env, codec->jfields.bundle_class, codec->jfields.bundle_init_id);
    if (ff_jni_exception_check(env, 1, codec) < 0 || !bundle)
        goto done;
    key = (*env)->NewStringUTF(env, "request-sync");
    if (ff_jni_exception_check(env, 1, codec) < 0 || !key)
        goto done;
    (*env)->CallVoidMethod(env, bundle, codec->jfields.bundle_put_int_id, key, (jint)0);
    if (ff_jni_exception_check(env, 1, codec) < 0)
        goto done;
    (*env)->CallVoidMethod(env, codec->object, codec->jfields.set_parameters_id, bundle);
    if (ff_jni_exception_check(env, 1, codec) >= 0)
        ret = 0;

done:
    if (key)
        (*env)->DeleteLocalRef(env, key);
    if (bundle)
        (*env)->DeleteLocalRef(env, bundle);
    return ret;
}

static const FFAMediaCodec media_codec_jni = {''')
replace('libavcodec/mediacodec_wrapper.c', '    .signalEndOfInputStream = mediacodec_jni_signalEndOfInputStream,', '''    .signalEndOfInputStream = mediacodec_jni_signalEndOfInputStream,
    .requestSyncFrame = mediacodec_jni_requestSyncFrame,''')
replace('libavcodec/mediacodecenc.c', 'static int mediacodec_send_dummy_frame(AVCodecContext *avctx)', '''int av_mediacodec_request_sync_frame(AVCodecContext *avctx)
{
    MediaCodecEncContext *s;

    if (!avctx || !avcodec_is_open(avctx) || !av_codec_is_encoder(avctx->codec) ||
        !avctx->codec->wrapper_name || strcmp(avctx->codec->wrapper_name, "mediacodec"))
        return AVERROR(EINVAL);
    s = avctx->priv_data;
    if (!s->codec || !s->codec->requestSyncFrame)
        return AVERROR(ENOSYS);
    return s->codec->requestSyncFrame(s->codec);
}

static int mediacodec_send_dummy_frame(AVCodecContext *avctx)''')
replace('libavcodec/mediacodec.h', '#endif /* AVCODEC_MEDIACODEC_H */', '''/* Request a sync frame from an open Java MediaCodec encoder on its encoding thread. */
int av_mediacodec_request_sync_frame(AVCodecContext *avctx);

#endif /* AVCODEC_MEDIACODEC_H */''')

# A virtual display only produces a frame when something changes. A still screen would keep the coarse first picture of
# the encoder: repeating the last frame a few times lets the following ones refine it.
replace('libavcodec/mediacodecenc.c', '    int operating_rate;\n', '    int operating_rate;\n    int repeat_frame_after;\n')
replace('libavcodec/mediacodecenc.c', '        ff_AMediaFormat_setInt32(format, "operating-rate", s->operating_rate);', '''        ff_AMediaFormat_setInt32(format, "operating-rate", s->operating_rate);
    if (s->repeat_frame_after > 0)
        ff_AMediaFormat_setInt64(format, "repeat-previous-frame-after", s->repeat_frame_after);''')
replace('libavcodec/mediacodecenc.c', '                    OFFSET(operating_rate), AV_OPT_TYPE_INT, {.i64 = 0}, 0, INT_MAX, VE },                  \\\n', '''                    OFFSET(operating_rate), AV_OPT_TYPE_INT, {.i64 = 0}, 0, INT_MAX, VE },                  \\
    { "repeat_frame_after", "Microseconds without a new surface frame before the previous one is encoded again",    \\
                    OFFSET(repeat_frame_after), AV_OPT_TYPE_INT, {.i64 = 0}, 0, INT_MAX, VE },              \\
''')

# QuicNet paces acquisition once for the whole desktop. Per-monitor waits would
# otherwise add up when several screens are static or refresh at different rates.
replace('libavfilter/vsrc_ddagrab.c', '    int        dup_frames;', '    int        dup_frames;\n    int        application_paced;')
replace('libavfilter/vsrc_ddagrab.c', '                                                   OFFSET(dup_frames), AV_OPT_TYPE_BOOL,       { .i64 = 1    },       0,       1, FLAGS },', '                                                   OFFSET(dup_frames), AV_OPT_TYPE_BOOL,       { .i64 = 1    },       0,       1, FLAGS },\n    { "application_paced", "let the caller pace desktop polling", OFFSET(application_paced), AV_OPT_TYPE_BOOL, { .i64 = 0 }, 0, 1, FLAGS },')
replace('libavfilter/vsrc_ddagrab.c', '        dda->time_timeout,\n        &frame_info,', '        dda->application_paced && !need_frame ? 0 : dda->time_timeout,\n        &frame_info,')
replace('libavfilter/vsrc_ddagrab.c', '    int64_t now, delay;', '    int64_t now = av_gettime_relative(), delay;')
replace('libavfilter/vsrc_ddagrab.c', '    time_frame += TIMER_RES64;\n    for (;;) {', '    time_frame += TIMER_RES64;\n    while (!dda->application_paced) {')

# With a single monitor, waiting for its next change beats polling on a free-running grid: the picture is encoded
# as soon as it exists instead of half a frame later on average.
replace('libavfilter/vsrc_ddagrab.c', '    int        application_paced;', '    int        application_paced;\n    int        paced_timeout;')
replace('libavfilter/vsrc_ddagrab.c', '    { "application_paced", "let the caller pace desktop polling", OFFSET(application_paced), AV_OPT_TYPE_BOOL, { .i64 = 0 }, 0, 1, FLAGS },', '    { "application_paced", "let the caller pace desktop polling", OFFSET(application_paced), AV_OPT_TYPE_BOOL, { .i64 = 0 }, 0, 1, FLAGS },\n    { "paced_timeout", "milliseconds a paced poll waits for a change", OFFSET(paced_timeout), AV_OPT_TYPE_INT, { .i64 = 0 }, 0, 1000, FLAGS },')
replace('libavfilter/vsrc_ddagrab.c', '        dda->application_paced && !need_frame ? 0 : dda->time_timeout,\n        &frame_info,', '        dda->application_paced && !need_frame ? dda->paced_timeout : dda->time_timeout,\n        &frame_info,')

# The live rate follows the network. FFmpeg restarts NVENC with an IDR on every change, which sends the largest
# possible frame exactly when the connection is full. NVENC applies a new rate without either.
replace('libavcodec/nvenc.c', '            params.resetEncoder = 1;\n            params.forceIDR = 1;\n\n            needs_encode_config = 1;', '            needs_encode_config = 1;')

for file, text in texts.items():
    path = root / file
    if path.read_text() != text:
        path.write_text(text)
