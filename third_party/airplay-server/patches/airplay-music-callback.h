/* Optional music extension to the receiver DLL. The callback runs while the
 * RAOP request is being handled. All pointers are borrowed for that call. */
#ifndef IPHONE_MIRROR_MUSIC_CALLBACK_H
#define IPHONE_MIRROR_MUSIC_CALLBACK_H
enum im_music_event { IM_MUSIC_BEGIN, IM_MUSIC_END, IM_MUSIC_TAGS, IM_MUSIC_ART, IM_MUSIC_REMOTE,
    IM_MUSIC_EVENT_READY, IM_MUSIC_EVENT_CLOSED, IM_MUSIC_PAUSED, IM_MUSIC_PLAYING };
typedef void (*im_music_callback)(void *context, const void *session, int event,
    const char *device, const char *name, const unsigned char *peer, int peer_length,
    const char *dacp, const char *active_remote, const void *data, int length);
#endif
