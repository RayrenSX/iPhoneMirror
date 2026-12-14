/* Included by raop.c after raop_conn_t. Only the RTSP control connection that
 * negotiated this audio stream owns these data and its remote credentials. */
static int im_music_receiver_enabled(const raop_conn_t *conn)
{
    const char *no_audio = getenv("IPHONE_MIRROR_DIAGNOSTIC_MIRROR_NO_AUDIO");
    return conn->raop->callbacks.music && !(no_audio && !strcmp(no_audio, "1"));
}

static void im_music_emit(raop_conn_t *conn, int type, const void *data, int length)
{
    if (conn->music_active && conn->raop->callbacks.music) {
        conn->raop->callbacks.music(conn->raop->callbacks.music_context, conn, type,
            conn->music_device, conn->music_name, conn->remote, conn->remotelen,
            conn->music_dacp, conn->music_remote, data, length);
    }
}

static void im_music_end(raop_conn_t *conn)
{
    im_music_emit(conn, IM_MUSIC_END, NULL, 0);
    conn->music_active = 0;
}

static void im_music_credentials(raop_conn_t *conn, http_request_t *request)
{
    const char *dacp = http_request_get_header(request, "DACP-ID");
    const char *remote = http_request_get_header(request, "Active-Remote");
    if (!dacp || !remote) return;
    if (strlen(dacp) >= sizeof(conn->music_dacp) ||
        strlen(remote) >= sizeof(conn->music_remote)) return;
    if (!strcmp(dacp, conn->music_dacp) && !strcmp(remote, conn->music_remote)) return;
    strcpy_s(conn->music_dacp, sizeof(conn->music_dacp), dacp);
    strcpy_s(conn->music_remote, sizeof(conn->music_remote), remote);
    im_music_emit(conn, IM_MUSIC_REMOTE, NULL, 0);
}
