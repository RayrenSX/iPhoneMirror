#include "Renderer/FrameInterpolation.h"
#include <cstdio>

using iPhoneMirror::renderer::detail::DlssSchedule;
int main() {
    if (DlssSchedule::select(0,300,60,6)!=5 || DlssSchedule::select(0,300,50,6)!=6 ||
        DlssSchedule::select(0,299,60,6)!=5 || DlssSchedule::select(6,300,60,2)!=2 ||
        DlssSchedule::select(3,300,60,6)!=3 || DlssSchedule::select(0,300,60,4)!=4) return 1;
    DlssSchedule batch;
    batch.begin(5,166667);
    if (batch.index!=5) return 2;
    batch.begin(5,333334);
    if (batch.index!=1) return 3;
    batch.begin(5,333334);
    if (batch.index!=5) return 4;
    batch.begin(5,2000000);
    if (batch.index!=5) return 5;
    for (int i=0;i<6;i++) batch.observe(true);
    if (batch.ceiling!=4) return 6;
    for (int i=0;i<180;i++) batch.observe(false);
    if (batch.ceiling!=5) return 7;
    // A temporary 90 FPS stream floor must not pin auto matching at 2x after
    // the stream is closed on a display where source frames should be bypassed.
    {
        DlssSchedule stream_boundary;
        for (std::uint64_t sample = 1; sample <= 20; ++sample)
            stream_boundary.update_ratio(0, 90.0, true, 48.0, true, sample, 6);
        if (stream_boundary.ratio != 1) return 12;
        stream_boundary.require_stream_generation(true);
        if (stream_boundary.ratio != 2) return 13;
        stream_boundary.require_stream_generation(false);
        for (std::uint64_t sample = 21; sample <= 25; ++sample)
            stream_boundary.update_ratio(0, 90.0, true, 48.0, true, sample, 6);
        if (stream_boundary.ratio != 1) return 14;
    }
    std::array<unsigned char,16*9> image{};
    if (batch.scene_cut(image.data(),image.size(),16,9,16)) return 8;
    image[0]=255;
    if (batch.scene_cut(image.data(),image.size(),16,9,16)) return 9;
    image.fill(255);
    if (!batch.scene_cut(image.data(),image.size(),16,9,16)) return 10;
    if (batch.scene_cut(nullptr,0,16,9,16)) return 11;
    // Low-latency scheduler tests: absolute deadlines, budget pre-trimming,
    // media-time subframe selection (A -> G2 -> G3 -> B), monotonic order,
    // and preemption when a newer native frame arrives.
    using iPhoneMirror::renderer::detail::DlssLatencyConfig;
    using iPhoneMirror::renderer::detail::DlssLowLatencyScheduler;
    using iPhoneMirror::renderer::detail::DlssPairPlan;
    using Clock = std::chrono::steady_clock;
    const auto t0 = Clock::now();
    // 1. Full-ratio native-first mode keeps 5X while anchoring deadline to received_at.
    {
        DlssLatencyConfig cfg{true, 0.0};
        const auto plan = DlssLowLatencyScheduler::plan_pair(
            t0 + DlssLowLatencyScheduler::from_ms(0.4), t0,
            100000, 266667, 16.667, 0.4, 5.8, 300, 5, 0.0, cfg);
        if (plan.planned_ratio != 5 || plan.skip_generation) return 18;
        const double dl = DlssLowLatencyScheduler::to_ms(plan.original_deadline - t0);
        if (dl < 13.0 || dl > 15.6) return 19;
    }
    // 2. Explicit tight budget pre-trims doomed frames (e.g. 6ms vs 5.8ms GPU -> skip, 10ms -> 2x, 12ms -> 3x).
    {
        DlssLatencyConfig cfg6{true, 6.0};
        const auto p6 = DlssLowLatencyScheduler::plan_pair(
            t0 + DlssLowLatencyScheduler::from_ms(0.3), t0,
            100000, 266667, 16.667, 0.3, 5.8, 300, 5, 0.0, cfg6);
        if (!p6.skip_generation || p6.budget_trimmed != 4) return 20;

        DlssLatencyConfig cfg10{true, 10.0};
        const auto p10 = DlssLowLatencyScheduler::plan_pair(
            t0 + DlssLowLatencyScheduler::from_ms(0.3), t0,
            100000, 266667, 16.667, 0.3, 5.8, 300, 5, 0.0, cfg10);
        if (p10.skip_generation || p10.planned_ratio < 2 || p10.planned_ratio > 3) return 21;

        DlssLatencyConfig cfg12{true, 12.0};
        const auto p12 = DlssLowLatencyScheduler::plan_pair(
            t0 + DlssLowLatencyScheduler::from_ms(0.3), t0,
            100000, 266667, 16.667, 0.3, 5.8, 300, 5, 0.0, cfg12);
        if (p12.skip_generation || p12.planned_ratio != 3) return 22;
    }
    // 3. Budget-aware media-time subframe selection on 5X when only 2 intermediates fit:
    //    must choose G2 (40%) -> G3 (60%) -> B (100%) instead of mechanical G1 -> G2 -> B.
    {
        DlssPairPlan plan{};
        plan.active = true;
        plan.explicit_budget = true;
        plan.received_at = t0;
        plan.pair_started = t0;
        plan.g1_gpu_ready = t0 + DlssLowLatencyScheduler::from_ms(5.0);
        plan.original_deadline = t0 + DlssLowLatencyScheduler::from_ms(13.0); // 8ms left, slot_min=2.67ms -> 2 intermediates + B
        plan.pts_prev = 100000;
        plan.pts_curr = 266667;
        plan.source_period_ms = 16.667;
        plan.display_period_ms = 3.333;
        plan.slot_min_ms = 2.67;
        plan.requested_ratio = 5;
        plan.planned_ratio = 5;
        plan.last_presented_idx = 0;

        const auto s1 = DlssLowLatencyScheduler::select_next(plan, plan.g1_gpu_ready, true, false, {});
        if (s1.next_index != 2) return 23; // G2 (40%)
        plan.last_presented_idx = s1.next_index;
        const auto s2 = DlssLowLatencyScheduler::select_next(plan, s1.due, true, false, {});
        if (s2.next_index != 3 && s2.next_index != 4) return 24; // G3 (60%) or G4 (80%), strictly advancing
        if (s2.next_index <= plan.last_presented_idx) return 25;
        plan.last_presented_idx = s2.next_index;
        const auto s3 = DlssLowLatencyScheduler::select_next(plan, s2.due, true, false, {});
        if (s3.next_index != 5) return 26; // native endpoint B
    }
    // 4. Preemption when a newer real native frame arrives drops remaining intermediates immediately.
    {
        DlssPairPlan plan{};
        plan.active = true;
        plan.received_at = t0;
        plan.pair_started = t0;
        plan.g1_gpu_ready = t0 + DlssLowLatencyScheduler::from_ms(5.0);
        plan.original_deadline = t0 + DlssLowLatencyScheduler::from_ms(14.0);
        plan.planned_ratio = 5;
        plan.last_presented_idx = 1;
        const auto now = t0 + DlssLowLatencyScheduler::from_ms(8.0);
        const auto step = DlssLowLatencyScheduler::select_next(plan, now, true, true, now);
        if (step.next_index != 5 || step.skipped_generated != 3 || step.due > now) return 27;
    }

    std::puts("DLSS ratio, fallback, recovery, timestamp and cut checks passed");
    std::puts("DLSS low-latency deadlines, pre-trimming, media-time selection and preemption passed");
}
