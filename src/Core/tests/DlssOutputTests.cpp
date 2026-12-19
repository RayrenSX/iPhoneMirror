#include "Renderer/DlssOutput.h"

#include <array>
#include <cstdio>
#include <limits>
#include <stdexcept>

using iPhoneMirror::renderer::DlssOutput;

int main() {
    auto expect = [](bool value, const char* message) {
        if (!value) throw std::runtime_error(message);
    };
    try {
        using iPhoneMirror::renderer::stream_phase_time;
        using iPhoneMirror::renderer::stream_source_turns;
        for (int turns = 0; turns < 4; ++turns)
            expect((turns + stream_source_turns(turns)) % 4 == 0,
                "stream restores decoded orientation independent of preview rotation");
        expect(stream_phase_time(100, 200, .5f) == 150 &&
            stream_phase_time(100, 200, 1.f) == 200 &&
            stream_phase_time(0, 200, .5f) == 0, "interpolate between the actual decoder content times");
        expect(!DlssOutput::valid_size(0, 2) && !DlssOutput::valid_size(2, 3) &&
            !DlssOutput::valid_size(3842, 1080) && DlssOutput::valid_size(3840, 2160),
            "expected even, supported NV12 dimensions");
        DlssOutput stream(2, 2);
        expect(stream.claim(1, 100), "first renderer owns the queue");
        expect(!stream.claim(2, 105), "the second renderer must not mix in frames");
        std::array<unsigned char, 12> padded{10,20,0,0,30,40,0,0,128,129,0,0};
        std::array<unsigned char, 6> out{};
        stream.publish(1, padded.data(), 4, 1000, false);
        const auto publish = [&](std::int64_t time, bool generated, unsigned char tag) {
            padded[0] = tag;
            stream.publish(1, padded.data(), 4, time, generated, time * 10);
        };
        publish(1050, true, 2);
        publish(1120, false, 3);
        const auto read = [&](std::int64_t time) {
            return stream.read(time, 100, out.data(), static_cast<unsigned>(out.size()));
        };
        expect(!stream.read(1050, 100, out.data(), 5) && !read(800), "size and future guards");
        std::int64_t content_ns{};
        expect(stream.read(1050, 100, out.data(), static_cast<unsigned>(out.size()), &content_ns) == 2 &&
            content_ns == 10500 && out[0] == 2 && out[2] == 30 && out[5] == 129,
            "select nearest timed generated frame and compact pitched Y and UV rows");
        expect(read(1120) == 1 && out[0] == 3 && !read(1120),
            "select timestamp-matched original and never consume a frame twice");
        publish(1250, false, 4);
        publish(1350, true, 5);
        expect(read(1300) == 2 && out[0] == 5, "equal distance should prefer a generated frame");
        publish(1500, true, 6);
        expect(!read(1701), "stale generated frames must not preempt original fallback");
        publish(1950, true, 7);
        expect(!read(1750) && read(1960) == 2 && out[0] == 7, "retain a future frame for a suitable slot");
        for (unsigned char i = 0; i < 100; ++i)
            publish(2000 + i * 50, i % 2 == 0, i);
        expect(!read(2000) && read(7000) == 1 && out[0] == 99,
            "overflow should retain recent pixels without replaying obsolete frames");
        publish(7100, true, 8);
        expect(stream.claim(2, 250) && !read(7100), "handoff should flush the previous window");
        publish(7200, true, 9);
        expect(!read(7200), "reject a delayed readback from the previous window");
        stream.publish(2, padded.data(), 4, 7250, false);
        stream.publish(2, padded.data(), 4, 7249, true);
        expect(read(7250) == 1 && !read(7250), "accept only strictly increasing producer timestamps");
        expect(!read((std::numeric_limits<std::int64_t>::max)()), "unrepresentable timestamp window");
        std::puts("Stream tap: NV12 pitch, timestamp selection, fallback window, ownership and overflow passed");
        return 0;
    } catch (const std::exception& error) {
        std::fprintf(stderr, "%s\n", error.what());
        return 1;
    }
}
