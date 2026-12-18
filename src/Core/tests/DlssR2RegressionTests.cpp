// Comprehensive automated regression tests for Mirract DLSS Round-2 fixes
// covering Items 01 (AudioSync vs real backlog), 02 (explicit budget GPU spike
// recovery & backoff), 03 (24/30/44/60 FPS cadence evenness), and 05 (true
// media PTS timeline mapping without algebraic cancellation).

#include "Capture/PreviewAudioSync.h"
#include "Renderer/FrameInterpolation.h"

#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <iostream>
#include <memory>
#include <numeric>
#include <string>
#include <vector>

namespace {
using Clock = std::chrono::steady_clock;
using iPhoneMirror::capture::PreviewAudioSync;
using iPhoneMirror::media::DecodedFrame;
using iPhoneMirror::renderer::detail::DlssBudgetRecovery;
using iPhoneMirror::renderer::detail::DlssLatencyConfig;
using iPhoneMirror::renderer::detail::DlssLowLatencyScheduler;
using iPhoneMirror::renderer::detail::DlssPairPlan;
using iPhoneMirror::renderer::detail::UpstreamLatencyTracker;

int failures = 0;

void expect(bool cond, const std::string& name, const std::string& detail = {}) {
    if (!cond) {
        ++failures;
        std::cerr << "[FAIL] " << name;
        if (!detail.empty()) std::cerr << " : " << detail;
        std::cerr << '\n';
    } else {
        std::cout << "[PASS] " << name;
        if (!detail.empty()) std::cout << " : " << detail;
        std::cout << '\n';
    }
}

void test_01_audio_sync_and_upstream_latency() {
    const auto epoch = Clock::now();

    // 1A. Real PreviewAudioSync across 0/10/20/30/50/80 ms fixed holds.
    for (unsigned delay_ms : {0U, 10U, 20U, 30U, 50U, 80U}) {
        PreviewAudioSync sync;
        UpstreamLatencyTracker tracker;
        unsigned generated_pairs = 0;
        unsigned total_pairs = 0;
        bool received_at_intact = true;
        std::int64_t prev_pts = 0;
        for (int i = 0; i < 80; ++i) {
            const auto now = epoch + DlssLowLatencyScheduler::from_ms(i * 16.667);
            auto f = std::make_shared<DecodedFrame>();
            f->width = 1920; f->height = 1080;
            f->timestamp_100ns = static_cast<std::int64_t>((i + 1) * 166667LL);
            f->received_at = now;
            sync.publish(f, delay_ms > 0);
            auto selected = sync.select(f, delay_ms, now);
            if (!selected || selected->timestamp_100ns == prev_pts) continue;
            // Original received_at must NEVER be mutated by PreviewAudioSync.
            const auto expected_recv = epoch + DlssLowLatencyScheduler::from_ms(
                static_cast<double>(selected->timestamp_100ns / 166667LL - 1) * 16.667);
            if (std::abs(DlssLowLatencyScheduler::to_ms(selected->received_at - expected_recv)) > 0.01)
                received_at_intact = false;
            if (prev_pts > 0) {
                ++total_pairs;
                const auto plan = DlssLowLatencyScheduler::plan_pair(
                    now + DlssLowLatencyScheduler::from_ms(0.5),
                    selected->received_at, selected->present_after.load(), Clock::time_point{},
                    prev_pts, selected->timestamp_100ns,
                    16.667, 0.3, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 0.0},
                    &tracker, nullptr);
                if (!plan.skip_generation) ++generated_pairs;
            }
            prev_pts = selected->timestamp_100ns;
        }
        const double gen_rate = total_pairs ? double(generated_pairs) / total_pairs : 0.0;
        expect(gen_rate >= 0.95 && received_at_intact,
            "01A_PreviewAudioSync_" + std::to_string(delay_ms) + "ms",
            "generated=" + std::to_string(generated_pairs) + "/" + std::to_string(total_pairs) +
            " recv_intact=" + std::to_string(received_at_intact));
    }

    // 1B. Sustained fixed upstream offset WITHOUT present_after (including >100 ms: no 100ms cliff).
    for (double offset_ms : {20.0, 50.0, 80.0, 120.0}) {
        UpstreamLatencyTracker tracker;
        unsigned generated = 0;
        for (int i = 0; i < 60; ++i) {
            const double jitter = ((i % 3) - 1) * 1.5; // +/- 1.5ms jitter
            const auto recv = epoch + DlssLowLatencyScheduler::from_ms(i * 16.667);
            const auto now = recv + DlssLowLatencyScheduler::from_ms(offset_ms + jitter);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, recv, Clock::time_point{}, Clock::time_point{},
                i * 166667LL, (i + 1) * 166667LL,
                16.667, 0.5, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 0.0},
                &tracker, nullptr);
            if (!plan.skip_generation) ++generated;
        }
        expect(generated >= 58,
            "01B_SustainedOffsetNoPresentAfter_" + std::to_string(int(offset_ms)) + "ms",
            "generated=" + std::to_string(generated) + "/60 baseline=" + std::to_string(tracker.baseline_ms()));
    }

    // 1C. Toggle audio sync live (0 -> 50 -> 0 ms) via PreviewAudioSync without stalling.
    {
        PreviewAudioSync sync;
        UpstreamLatencyTracker tracker;
        unsigned gen_phase1 = 0, gen_phase2 = 0, gen_phase3 = 0;
        std::int64_t prev_pts = 0;
        for (int i = 0; i < 120; ++i) {
            const unsigned delay = (i >= 40 && i < 80) ? 50U : 0U;
            const auto now = epoch + DlssLowLatencyScheduler::from_ms(i * 16.667);
            auto f = std::make_shared<DecodedFrame>();
            f->width = 1920; f->height = 1080;
            f->timestamp_100ns = (i + 1) * 166667LL;
            f->received_at = now;
            sync.publish(f, delay > 0);
            auto sel = sync.select(f, delay, now);
            if (!sel || sel->timestamp_100ns == prev_pts) continue;
            if (prev_pts > 0) {
                const auto plan = DlssLowLatencyScheduler::plan_pair(
                    now + DlssLowLatencyScheduler::from_ms(0.5),
                    sel->received_at, sel->present_after.load(), Clock::time_point{},
                    prev_pts, sel->timestamp_100ns,
                    16.667, 0.3, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 0.0},
                    &tracker, nullptr);
                if (!plan.skip_generation) {
                    if (i < 40) ++gen_phase1;
                    else if (i < 80) ++gen_phase2;
                    else ++gen_phase3;
                }
            }
            prev_pts = sel->timestamp_100ns;
        }
        expect(gen_phase1 >= 35 && gen_phase2 >= 30 && gen_phase3 >= 35,
            "01C_LiveAudioSyncToggle_0_50_0",
            "p1=" + std::to_string(gen_phase1) + " p2=" + std::to_string(gen_phase2) + " p3=" + std::to_string(gen_phase3));
    }

    // 1D. Sudden real backlog burst (+25 ms for 2 frames during steady 50 ms hold) MUST trigger skip,
    //     and immediately recover when backlog clears; sustained step-up (0 -> 50 ms) converges in <= 5 frames.
    {
        UpstreamLatencyTracker tracker;
        bool burst_skipped = true;
        bool post_burst_recovered = true;
        for (int i = 0; i < 40; ++i) {
            const double extra = (i == 20 || i == 21) ? 25.0 : 0.0;
            const auto recv = epoch + DlssLowLatencyScheduler::from_ms(i * 16.667);
            const auto now = recv + DlssLowLatencyScheduler::from_ms(50.0 + extra);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, recv, Clock::time_point{}, Clock::time_point{},
                i * 166667LL, (i + 1) * 166667LL,
                16.667, 0.3, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 0.0},
                &tracker, nullptr);
            if (i == 20 || i == 21) {
                if (!plan.skip_generation) burst_skipped = false;
            } else if (i >= 22) {
                if (plan.skip_generation) post_burst_recovered = false;
            }
        }
        expect(burst_skipped && post_burst_recovered,
            "01D_RealBacklogBurstSkippedAndRecovered",
            "burst_skipped=" + std::to_string(burst_skipped) +
            " recovered=" + std::to_string(post_burst_recovered));

        UpstreamLatencyTracker step_tracker;
        int step_skips = 0;
        int post_step_gen = 0;
        for (int i = 0; i < 50; ++i) {
            const double off = i < 20 ? 0.5 : 50.5;
            const auto recv = epoch + DlssLowLatencyScheduler::from_ms(i * 16.667);
            const auto now = recv + DlssLowLatencyScheduler::from_ms(off);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, recv, Clock::time_point{}, Clock::time_point{},
                i * 166667LL, (i + 1) * 166667LL,
                16.667, 0.3, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 0.0},
                &step_tracker, nullptr);
            if (i >= 20 && plan.skip_generation) ++step_skips;
            if (i >= 25 && !plan.skip_generation) ++post_step_gen;
        }
        expect(step_skips <= 4 && post_step_gen == 25,
            "01E_LatencyStepUpConvergesFast",
            "step_skips=" + std::to_string(step_skips) + " post_step_gen=" + std::to_string(post_step_gen));
    }
}

void test_02_gpu_spike_recovery_and_backoff() {
    // 2A. Single 25 ms GPU spike in explicit 10 ms budget recovers within < 1s (<= 20 frames)
    //     and reports planned_ratio == 1 whenever skipping generation.
    {
        auto t = Clock::now();
        DlssBudgetRecovery recovery;
        double estimate = 5.8;
        int skipped_after_spike = 0;
        int recovered_at = -1;
        bool ratio_honest_on_skip = true;
        double gap_ms = 16.667;
        for (int n = 0; n < 120; ++n) {
            const auto now = t + DlssLowLatencyScheduler::from_ms(0.5);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, t, Clock::time_point{}, Clock::time_point{},
                n * 166667LL, (n + 1) * 166667LL,
                16.667, 0.3, estimate, 300, 5, 0.0, DlssLatencyConfig{true, 10.0},
                nullptr, &recovery);
            if (!plan.skip_generation) {
                const double sample = (n == 10) ? 25.0 : 5.8;
                const double alpha = (gap_ms > 200.0 && sample < estimate) ? 0.80 : 0.25;
                estimate = estimate * (1.0 - alpha) + sample * alpha;
                gap_ms = 16.667;
                if (n > 10 && recovered_at < 0 && skipped_after_spike > 0 && !plan.is_recovery_probe)
                    recovered_at = n - 10;
            } else {
                if (plan.planned_ratio != 1U) ratio_honest_on_skip = false;
                if (n > 10) ++skipped_after_spike;
                gap_ms += 16.667;
            }
            t += DlssLowLatencyScheduler::from_ms(16.667);
        }
        expect(skipped_after_spike <= 20 && recovered_at > 0 && recovered_at <= 25 &&
               recovery.probe_interval == DlssBudgetRecovery::InitialProbeInterval && ratio_honest_on_skip,
            "02A_10msBudget_Single25msSpikeRecovery",
            "skipped=" + std::to_string(skipped_after_spike) +
            " recovered_at_frame=" + std::to_string(recovered_at) +
            " final_est=" + std::to_string(estimate) +
            " probes=" + std::to_string(recovery.probe_count) +
            " interval=" + std::to_string(recovery.probe_interval));
    }

    // 2B. Sustained overload (6 ms budget vs 5.8 ms GPU) applies bounded exponential backoff
    //     15 -> 30 -> 60 -> 120 and stays bounded at 120 without thrashing.
    {
        auto t = Clock::now();
        DlssBudgetRecovery recovery;
        std::vector<int> probe_frames;
        for (int n = 0; n < 300; ++n) {
            const auto now = t + DlssLowLatencyScheduler::from_ms(0.5);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, t, Clock::time_point{}, Clock::time_point{},
                n * 166667LL, (n + 1) * 166667LL,
                16.667, 0.3, 5.8, 300, 5, 0.0, DlssLatencyConfig{true, 6.0},
                nullptr, &recovery);
            if (plan.is_recovery_probe) probe_frames.push_back(n);
            t += DlssLowLatencyScheduler::from_ms(16.667);
        }
        const bool backoff_ok = probe_frames.size() >= 4 && probe_frames.size() <= 6 &&
            recovery.probe_interval == DlssBudgetRecovery::MaxProbeInterval;
        expect(backoff_ok,
            "02B_6msBudget_BoundedExponentialBackoff",
            "probes=" + std::to_string(probe_frames.size()) +
            " final_interval=" + std::to_string(recovery.probe_interval));
    }

    // 2C. Sustained high GPU load (14 ms for 80 frames) followed by return to 5.5 ms must recover.
    {
        auto t = Clock::now();
        DlssBudgetRecovery recovery;
        double estimate = 5.5;
        double gap_ms = 16.667;
        int recovered_after_load = -1;
        for (int n = 0; n < 240; ++n) {
            const auto now = t + DlssLowLatencyScheduler::from_ms(0.5);
            const auto plan = DlssLowLatencyScheduler::plan_pair(
                now, t, Clock::time_point{}, Clock::time_point{},
                n * 166667LL, (n + 1) * 166667LL,
                16.667, 0.3, estimate, 300, 5, 0.0, DlssLatencyConfig{true, 10.0},
                nullptr, &recovery);
            if (!plan.skip_generation) {
                const double sample = (n >= 10 && n < 90) ? 14.0 : 5.5;
                const double alpha = (gap_ms > 200.0) ? (sample < estimate ? 0.80 : 0.45) : 0.25;
                estimate = estimate * (1.0 - alpha) + sample * alpha;
                gap_ms = 16.667;
                if (n >= 90 && recovered_after_load < 0 && !plan.is_recovery_probe)
                    recovered_after_load = n - 90;
            } else {
                gap_ms += 16.667;
            }
            t += DlssLowLatencyScheduler::from_ms(16.667);
        }
        expect(recovered_after_load >= 0 && recovered_after_load <= 125 && estimate < 7.0,
            "02C_SustainedHighLoadThenRecovery",
            "recovered_frames_after_load=" + std::to_string(recovered_after_load) +
            " final_est=" + std::to_string(estimate));
    }
}

void test_03_multi_rate_cadence_evenness() {
    struct RateCase { const char* name; double fps; unsigned ratio; double max_std_ms; double min_ratio; double max_ratio; };
    const RateCase cases[] = {
        {"03A_24fps_2x", 24.0, 2, 3.0, 0.65, 1.35},
        {"03B_30fps_2x", 30.0, 2, 3.0, 0.65, 1.35},
        {"03C_30fps_3x", 30.0, 3, 3.0, 0.55, 1.45},
        {"03D_44fps_2x", 44.0, 2, 3.0, 0.60, 1.40},
        {"03E_60fps_2x", 60.0, 2, 3.0, 0.55, 1.45},
        {"03F_60fps_5x", 60.0, 5, 2.5, 0.45, 2.25},
    };
    const auto origin = Clock::now();
    for (const auto& c : cases) {
        const double period_ms = 1000.0 / c.fps;
        const double target_iv = period_ms / c.ratio;
        std::vector<double> present_times_ms;
        Clock::time_point prev_native{};
        for (int n = 0; n < 30; ++n) {
            const auto recv = origin + DlssLowLatencyScheduler::from_ms(n * period_ms);
            const auto start = recv + DlssLowLatencyScheduler::from_ms(0.5);
            auto plan = DlssLowLatencyScheduler::plan_pair(
                start, recv, Clock::time_point{}, prev_native,
                static_cast<std::int64_t>(n * period_ms * 10000.0),
                static_cast<std::int64_t>((n + 1) * period_ms * 10000.0),
                period_ms, 0.3, 5.8, 300, c.ratio, 0.0, DlssLatencyConfig{true, 0.0});
            auto cur = start + DlssLowLatencyScheduler::from_ms(1.0); // async G1 submit
            present_times_ms.push_back(DlssLowLatencyScheduler::to_ms(cur - origin));
            plan.last_presented_idx = 1;
            while (plan.last_presented_idx < plan.planned_ratio) {
                const auto step = DlssLowLatencyScheduler::select_next(plan, cur, true, false, {});
                cur = step.due;
                present_times_ms.push_back(DlssLowLatencyScheduler::to_ms(cur - origin));
                plan.last_presented_idx = step.next_index;
            }
            prev_native = cur;
        }
        std::vector<double> intervals;
        for (std::size_t i = 2; i < present_times_ms.size(); ++i)
            intervals.push_back(present_times_ms[i] - present_times_ms[i - 1]);
        const double mean = std::accumulate(intervals.begin(), intervals.end(), 0.0) / intervals.size();
        double var = 0.0, min_iv = 1e9, max_iv = 0.0;
        for (double v : intervals) {
            var += (v - mean) * (v - mean);
            min_iv = std::min(min_iv, v);
            max_iv = std::max(max_iv, v);
        }
        const double stddev = std::sqrt(var / intervals.size());
        expect(stddev <= c.max_std_ms && min_iv >= target_iv * c.min_ratio && max_iv <= target_iv * c.max_ratio,
            c.name,
            "target=" + std::to_string(target_iv) + " mean=" + std::to_string(mean) +
            " std=" + std::to_string(stddev) + " min=" + std::to_string(min_iv) +
            " max=" + std::to_string(max_iv));
    }
}

void test_05_media_time_mapping() {
    const auto t0 = Clock::now();

    // 5A. Same remaining slot count (2 gen slots) at two different target display times
    //     must select different media-aligned indices (proves no algebraic cancellation).
    {
        auto make_plan = [&](double elapsed_ms, double deadline_ms, double pts_span_ms) {
            DlssPairPlan p{};
            p.active = true;
            p.explicit_budget = true;
            p.received_at = t0;
            p.release_at = t0;
            p.media_window_start = t0;
            p.pair_started = t0;
            p.g1_gpu_ready = t0 + DlssLowLatencyScheduler::from_ms(elapsed_ms);
            p.original_deadline = t0 + DlssLowLatencyScheduler::from_ms(deadline_ms);
            p.media_window_end = p.original_deadline;
            p.pts_prev = 100000;
            p.pts_curr = 100000 + static_cast<std::int64_t>(pts_span_ms * 10000.0);
            p.media_pts_valid = true;
            p.media_span_ms = pts_span_ms;
            p.source_period_ms = pts_span_ms;
            p.display_period_ms = 3.333;
            p.slot_min_ms = 2.67;
            p.requested_ratio = 5;
            p.planned_ratio = 5;
            p.last_presented_idx = 0;
            return p;
        };
        auto early_plan = make_plan(4.0, 12.0, 20.0);
        const auto s_early = DlssLowLatencyScheduler::select_next(
            early_plan, t0 + DlssLowLatencyScheduler::from_ms(4.0), true, false, {});
        auto late_plan = make_plan(12.0, 20.0, 20.0);
        const auto s_late = DlssLowLatencyScheduler::select_next(
            late_plan, t0 + DlssLowLatencyScheduler::from_ms(12.0), true, false, {});
        expect(s_late.next_index > s_early.next_index,
            "05A_MediaTime_SameSlotsDifferentTargetTime",
            "early_idx=" + std::to_string(s_early.next_index) +
            " late_idx=" + std::to_string(s_late.next_index));
    }

    // 5B. PTS jump (>200ms) or invalid/backward PTS falls back safely without NaN or OOB.
    {
        for (std::int64_t delta : {0LL, -50000LL, 5'000'000LL}) {
            auto plan = DlssLowLatencyScheduler::plan_pair(
                t0 + DlssLowLatencyScheduler::from_ms(0.5), t0, Clock::time_point{}, Clock::time_point{},
                1000000, 1000000 + delta, 16.667, 0.3, 5.0, 300, 5, 0.0, DlssLatencyConfig{true, 13.0});
            const double alpha = DlssLowLatencyScheduler::media_alpha_for_display_time(
                plan, t0 + DlssLowLatencyScheduler::from_ms(8.0));
            const unsigned init_idx = DlssLowLatencyScheduler::select_initial_index(plan, t0 + DlssLowLatencyScheduler::from_ms(5.0));
            expect(!plan.media_pts_valid && std::isfinite(alpha) && alpha >= 0.0 && alpha <= 1.0 &&
                   init_idx >= 1U && init_idx <= plan.planned_ratio,
                "05B_PtsJumpSafeFallback_" + std::to_string(delta),
                "alpha=" + std::to_string(alpha) + " init_idx=" + std::to_string(init_idx));
        }
    }

    // 5C. select_initial_index() > 1 and subsequent select_next() strictly monotonic to M.
    {
        DlssPairPlan plan{};
        plan.active = true;
        plan.explicit_budget = true;
        plan.received_at = t0;
        plan.release_at = t0;
        plan.media_window_start = t0;
        plan.pair_started = t0;
        plan.g1_gpu_ready = t0 + DlssLowLatencyScheduler::from_ms(6.5);
        plan.original_deadline = t0 + DlssLowLatencyScheduler::from_ms(12.0); // 5.5ms left -> k_fit=2 on M=5
        plan.pts_prev = 100000;
        plan.pts_curr = 266667; // 16.667ms -> at 6.5ms alpha=0.39 -> G2 (2)
        plan.media_pts_valid = true;
        plan.media_span_ms = 16.667;
        plan.source_period_ms = 16.667;
        plan.display_period_ms = 3.333;
        plan.slot_min_ms = 2.67;
        plan.requested_ratio = 5;
        plan.planned_ratio = 5;
        const unsigned init_idx = DlssLowLatencyScheduler::select_initial_index(
            plan, t0 + DlssLowLatencyScheduler::from_ms(6.5));
        plan.last_presented_idx = init_idx;
        std::vector<unsigned> seq{init_idx};
        auto cur = t0 + DlssLowLatencyScheduler::from_ms(6.5);
        while (plan.last_presented_idx < plan.planned_ratio) {
            const auto step = DlssLowLatencyScheduler::select_next(plan, cur, true, false, {});
            seq.push_back(step.next_index);
            cur = step.due;
            plan.last_presented_idx = step.next_index;
            if (seq.size() > 10) break;
        }
        bool strictly_inc = true;
        for (std::size_t i = 1; i < seq.size(); ++i)
            if (seq[i] <= seq[i - 1]) strictly_inc = false;
        expect(init_idx >= 2U && strictly_inc && seq.back() == 5U,
            "05C_InitialIndexGt1_StrictMonotonic",
            "init=" + std::to_string(init_idx) + " seq_len=" + std::to_string(seq.size()));
    }
}

} // namespace

int main() {
    test_01_audio_sync_and_upstream_latency();
    test_02_gpu_spike_recovery_and_backoff();
    test_03_multi_rate_cadence_evenness();
    test_05_media_time_mapping();
    std::cout << "Total failures: " << failures << '\n';
    return failures == 0 ? 0 : 1;
}
