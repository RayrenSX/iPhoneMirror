param([Parameter(Mandatory)][string]$SourceRoot)
$ErrorActionPreference = 'Stop'
function Open-Source([string]$name) {
    $script:path = Join-Path $SourceRoot $name
    $script:source = [IO.File]::ReadAllText($script:path).Replace("`r`n", "`n")
}
function Replace-Once([string]$old, [string]$new) {
    $old = $old.Replace("`r`n", "`n")
    if ([regex]::Matches($script:source, [regex]::Escape($old)).Count -ne 1) {
        throw "Music patch anchor missing or ambiguous in ${path}: $old"
    }
    $script:source = $script:source.Replace($old, $new.Replace("`r`n", "`n"))
}
function Save-Source { [IO.File]::WriteAllText($path, $source, [Text.UTF8Encoding]::new($true)) }
$include = Join-Path $SourceRoot 'AirPlayServerLib/include'
$lib = Join-Path $SourceRoot 'AirPlayServerLib/lib'
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'airplay-music-callback.h') -Destination $include -Force
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'airplay-music-session.h') -Destination $lib -Force
Open-Source 'AirPlayServerLib/include/raop.h'
if ($source.Contains('im_music_callback music;')) { return }
Replace-Once 'struct raop_callbacks_s {' "#include `"airplay-music-callback.h`"`nstruct raop_callbacks_s {`n    im_music_callback music;`n    void *music_context;"
Save-Source
Open-Source 'AirPlayServerLib/lib/raop.c'
Replace-Once 'int mirror_started;' @'
int mirror_started;
    int music_active, music_mirroring, music_audio_only;
    char music_name[128], music_device[128], music_dacp[32], music_remote[16];
'@
Replace-Once '#include "raop_handlers.h"' "#include `"airplay-music-session.h`"`n#include `"raop_handlers.h`""
Replace-Once 'else reject = 1;' 'else if (!im_music_receiver_enabled(conn)) reject = 1;'
Replace-Once '(!conn->mirror_session_requested || !conn->mirror_started)) reject = 1;' @'
            !(conn->raop_rtp && (conn->music_audio_only ||
                (conn->mirror_session_requested &&
                 (conn->mirror_started || im_music_receiver_enabled(conn)))))) reject = 1;
'@
Replace-Once '/* IPHONE_MIRROR_REJECT_SCREEN_ON_VIDEO */' "im_music_credentials(conn, request);`n    /* IPHONE_MIRROR_REJECT_SCREEN_ON_VIDEO */"
Replace-Once 'iphone_mirror_event_stop(conn);' "im_music_end(conn);`n`tiphone_mirror_event_stop(conn);"
$source += @'

int im_music_queue_event_command(const void *key, unsigned int command)
{
    const raop_conn_t *conn = key;
    if (!conn || command < 1 || command > 5 || !iphone_mirror_music_event_ready(conn)) return 0;
    return InterlockedCompareExchange(&conn->audio_event->pending_command, (LONG)command, 0) == 0;
}
'@
Save-Source
Open-Source 'AirPlayServerLib/lib/raop_handlers.h'
# The old bridge only stored DACP credentials in the RTP thread. Do not log
# the control token; the pairing/credentials belong to the RTSP connection.
$begin = $source.IndexOf('    dacp_id = http_request_get_header(request, "DACP-ID");')
$end = $source.IndexOf('    transport = http_request_get_header(request, "Transport");', $begin)
if ($begin -lt 0 -or $end -le $begin) { throw 'DACP SETUP block missing' }
$source = $source.Remove($begin, $end - $begin)
Replace-Once '    const char *dacp_id;' ''
Replace-Once '    const char *active_remote_header;' ''
Replace-Once '        conn->raop_rtp = raop_rtp_init(' @'
        im_music_end(conn);
        iphone_mirror_event_stop(conn);
        strncpy_s(conn->music_device, sizeof(conn->music_device), deviceId ? deviceId : "", _TRUNCATE);
        strncpy_s(conn->music_name, sizeof(conn->music_name), name ? name : "", _TRUNCATE);
        {
            uint8_t mirror = 0;
            plist_t flag = plist_dict_get_item(root_node, "isScreenMirroringSession");
            if (PLIST_IS_BOOLEAN(flag)) plist_get_bool_val(flag, &mirror);
            conn->music_mirroring = mirror != 0;
            /* Some senders omit the optional flag. Type 96 can establish
             * music after the initial key setup if mirroring was not declared.
             * A later type 110 ends music and starts screen mirroring. */
            conn->music_audio_only = !mirror && im_music_receiver_enabled(conn);
        }
        conn->raop_rtp = raop_rtp_init(
'@
Replace-Once 'if (conn->raop_rtp_mirror && iphone_mirror_diagnostic_mirror_audio_event()) {' @'
if (conn->raop_rtp_mirror && (conn->music_audio_only || iphone_mirror_diagnostic_mirror_audio_event())) {
'@
Replace-Once 'const unsigned short event_port = iphone_mirror_event_start(conn);' @'
const unsigned short event_port = conn->music_audio_only ?
                iphone_mirror_event_start_mode(conn, 0) : iphone_mirror_event_start(conn);
'@
Replace-Once 'conn->mirror_started = 1; /* IPHONE_MIRROR_MARK_MIRROR_STARTED */' @'
im_music_end(conn);
            conn->music_mirroring = 1;
            conn->music_audio_only = 0;
            conn->mirror_started = 1; /* IPHONE_MIRROR_MARK_MIRROR_STARTED */
'@
Replace-Once 'stream_codec_type, &cport, &tport, &dport);' @'
stream_codec_type, &cport, &tport, &dport);
            if (dport && !conn->music_mirroring && !conn->music_active && conn->music_device[0]) {
                conn->music_active = 1;
                im_music_emit(conn, IM_MUSIC_BEGIN, NULL, 0);
                if (iphone_mirror_music_event_ready(conn)) im_music_emit(conn, IM_MUSIC_EVENT_READY, NULL, 0);
            }
            if (dport && conn->music_active && iphone_mirror_music_event_ready(conn))
                im_music_emit(conn, IM_MUSIC_PLAYING, NULL, 0);
'@
Replace-Once 'raop_rtp_set_coverart(conn->raop_rtp, data, datalen);' @'
if (datalen >= 0 && datalen <= 2 * 1024 * 1024)
                im_music_emit(conn, IM_MUSIC_ART, data, datalen);
'@
Replace-Once 'raop_rtp_set_metadata(conn->raop_rtp, data, datalen);' @'
if (datalen >= 0 && datalen <= 256 * 1024)
                im_music_emit(conn, IM_MUSIC_TAGS, data, datalen);
'@
Replace-Once 'logger_log(conn->raop->logger, LOGGER_DEBUG, "teardown raop");' @'
if (conn->music_active && iphone_mirror_music_event_ready(conn)) {
            /* The sender stopped only its RTP stream. Its control connection
             * can still resume playback or switch tracks. */
            im_music_emit(conn, IM_MUSIC_PAUSED, NULL, 0);
        } else {
            im_music_end(conn);
        }
        logger_log(conn->raop->logger, LOGGER_DEBUG, "teardown raop");
'@
Replace-Once 'logger_log(conn->raop->logger, LOGGER_DEBUG, "teardown client");' "im_music_end(conn);`n        logger_log(conn->raop->logger, LOGGER_DEBUG, `"teardown client`");"
Save-Source
Open-Source 'airplay2dll/FgAirplayServer.h'
Replace-Once 'float setScale(float fRatio);' "im_music_callback music = nullptr;`n    void *music_context = nullptr;`n    float setScale(float fRatio);"
Save-Source
Open-Source 'airplay2dll/src/FgAirplayServer.cpp'
Replace-Once 'm_pRaop = raop_init(10, &m_stRaopCB);' @'
m_stRaopCB.music = music;
        m_stRaopCB.music_context = music_context;
        m_pRaop = raop_init(10, &m_stRaopCB);
'@
Save-Source
Open-Source 'airplay2dll/src/Airplay2Export.cpp'
$source += @'

extern "C" __declspec(dllexport) void *fgServerStartWithMusic(const char *name,
    unsigned int raopPort, unsigned int airplayPort, IAirServerCallback *callback,
    void *context, im_music_callback music)
{
    auto *server = new FgAirplayServer();
    server->music = music;
    server->music_context = context;
    server->start(name, raopPort, airplayPort, callback);
    return server;
}

extern "C" int im_music_queue_event_command(const void *session, unsigned int command);

extern "C" __declspec(dllexport) int fgServerSendMusicEventCommand(const void *session, unsigned int command)
{
    return im_music_queue_event_command(session, command);
}
'@
Save-Source
