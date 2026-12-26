#pragma once

#include <algorithm>
#include <array>
#include <chrono>
#include <cmath>
#include <cstdint>
#include <utility>

namespace iPhoneMirror::renderer::detail {

// Limit work per generated frame. The source endpoint keeps its original
// resolution and is rendered independently of the provider's input size.
inline std::pair<unsigned, unsigned> inference_size(unsigned w, unsigned h, bool vendor,
    unsigned multiplier, unsigned fps) noexcept {
    const double pixels = vendor ? 960.0 * 540 : (multiplier > 2 || (!multiplier && fps > 144))
        ? 512.0 * 320 : 640.0 * 384;
    if (double(w) * h <= pixels) return {w,h};
    const auto scale = std::sqrt(pixels / (double(w) * h));
    auto side = [scale](unsigned value) { return std::max(1U, unsigned(value * scale) & ~1U); };
    return {side(w), side(h)};
}

// Use decoded timestamps, not the presentation clock. Ignore a single
// dropped packet and avoid rebuilding the schedule for fractional-rate jitter.
class SourceRate {
    std::array<double, 9> intervals_{};
    unsigned count_{}, cursor_{}, rate_{};
    std::int64_t last_{};
    double sample_seconds_{};
    unsigned sample_frames_{}, measured_{};
    double exact_fps_{};
    double measured_fps_{};
    unsigned stable_streak_{};
    std::uint64_t generation_{};
public:
    void push(std::int64_t pts) noexcept {
        if (last_ && pts == last_) return; // Redraw/refresh of the same frame must not reset stability.
        const double dt = (static_cast<double>(pts) - last_) / 1e7;
        const auto previous = last_;
        last_ = pts;
        ++generation_;
        if (!previous) return;
        if (dt < 0.0) {
            // Backward timestamp jump: invalidate stability until fresh frames arrive.
            sample_seconds_ = 0.0;
            sample_frames_ = measured_ = 0;
            measured_fps_ = 0.0;
            exact_fps_ = 0.0;
            stable_streak_ = 0;
            return;
        }
        if (dt < 1.0 / 250.0) {
            // Burst / duplicate packet: ignore interval and require fresh stability.
            stable_streak_ = 0;
            return;
        }
        if (dt > 0.125) {
            // Pause / stall: clear windowed average and require fresh stability on resume.
            sample_seconds_ = 0.0;
            sample_frames_ = measured_ = 0;
            measured_fps_ = 0.0;
            stable_streak_ = 0;
            return;
        }
        // A 44 fps stream on a 60 Hz iPad alternates one and two display ticks.
        // The median is useful for deadlines but overstates the 2x target.
        sample_seconds_ += dt;
        ++sample_frames_;
        if (sample_seconds_ >= 0.499) {
            measured_fps_ = static_cast<double>(sample_frames_) / sample_seconds_;
            measured_ = static_cast<unsigned>(std::lround(measured_fps_));
            sample_seconds_ = 0.0;
            sample_frames_ = 0;
        }
        intervals_[cursor_] = dt;
        cursor_ = (cursor_ + 1) % 9;
        if (count_ < 9) ++count_;
        if (stable_streak_ < 1000000U) ++stable_streak_;
        if (count_ < 5) return;
        auto sorted = intervals_;
        std::sort(sorted.begin(), sorted.begin() + count_);
        const double median_dt = sorted[count_ / 2];
        const double median_hz = median_dt > 0.0 ? (1.0 / median_dt) : 0.0;
        const auto hz = static_cast<unsigned>(std::lround(median_hz));
        if (hz + 1 < rate_ || hz > rate_ + 1) rate_ = hz;
        const unsigned lo = count_ / 4;
        const unsigned hi = std::min(count_ - 1, count_ - 1 - lo);
        const double iqr_ratio = median_dt > 0.0 ? (sorted[hi] - sorted[lo]) / median_dt : 0.0;
        if (measured_fps_ > 0.0 && iqr_ratio > 0.20) {
            exact_fps_ = measured_fps_;
        } else {
            exact_fps_ = median_hz;
        }
    }
    unsigned measured_target(unsigned multiplier) const noexcept {
        return measured_ ? std::min(1000U, measured_ * multiplier) : target(multiplier);
    }
    unsigned target(unsigned multiplier) const noexcept {
        return std::min(1000U, (rate_ ? rate_ : 60U) * multiplier);
    }
    bool stable() const noexcept {
        return count_ >= 5 && stable_streak_ >= 8 && exact_fps_ >= 5.0;
    }
    double stable_fps() const noexcept {
        return stable() ? exact_fps_ : 0.0;
    }
    std::uint64_t generation() const noexcept { return generation_; }
    void reset_stability() noexcept { stable_streak_ = 0; }
    double median_interval_ms() const noexcept {
        if (count_ == 0) return 1000.0 / (rate_ ? rate_ : 60U);
        auto sorted = intervals_;
        std::sort(sorted.begin(), sorted.begin() + count_);
        return sorted[count_ / 2] * 1000.0;
    }
    double jitter_ms() const noexcept {
        if (count_ < 3) return 0.5;
        auto sorted = intervals_;
        std::sort(sorted.begin(), sorted.begin() + count_);
        const unsigned lo = count_ / 4;
        const unsigned hi = std::min(count_ - 1, count_ - 1 - lo);
        return std::max(0.0, (sorted[hi] - sorted[lo]) * 500.0);
    }
};

// The renderer samples a pair on the output clock. Keep the fractional part
// across pairs so e.g. 60 -> 144 does not round to a fixed number of copies.
class InterpolationClock {
    using Clock = std::chrono::steady_clock;
    using Seconds = std::chrono::duration<double>;
    Clock::time_point start_{};
    std::int64_t pts_{};
    double period_{};
    double offset_{};

public:
    void push(Clock::time_point now, std::int64_t pts, unsigned fps) noexcept {
        const double tick = 1.0 / fps;
        const double elapsed = Seconds(now - start_).count();
        const double media = (static_cast<double>(pts) - static_cast<double>(pts_)) / 1e7;
        const double interval = media > 0 && media <= 0.1 ? media : elapsed;
        const bool continuous = start_ != Clock::time_point{} && elapsed <= 0.1 &&
            media >= 0 && media <= 0.1 && interval > tick * 1.01;
        // Bound jitter and discard accumulated debt after a stall or seek.
        const double residual = period_ > 0 ? Seconds(now - start_).count() + offset_ - period_ : 0;
        offset_ = continuous ? std::clamp(residual, -tick * 0.75, tick * 0.75) : 0;
        period_ = continuous ? interval : 0;
        start_ = now;
        pts_ = pts;
    }

    [[nodiscard]] float phase(Clock::time_point now, unsigned fps) const noexcept {
        if (period_ == 0) return 1;
        const double value = (Seconds(now - start_).count() + offset_ + 1.0 / fps) / period_;
        return value >= 0.995 ? 1.0F : static_cast<float>(std::clamp(value, 0.0, 1.0));
    }
};

enum class DlssPerfFeedback : std::uint8_t {
    Healthy,    // Pair completed cleanly within local budget: reset late, advance recovery progress.
    Neutral,    // Pure input-side burst preemption / upstream catch-up: keep ceiling, good, and late intact.
    Overloaded, // Real GPU / Present / local-deadline overload: reset good, advance late, downshift at threshold.
};

// Fixed modes are upper bounds. Auto picks a whole multiplier for this monitor,
// or 1 (bypass generation) when input already meets or nears display refresh rate.
// Keep the ratio stable for the lifetime of each submitted NGX batch.
struct DlssSchedule {
    static constexpr unsigned DownshiftLateThreshold = 6U;
    static constexpr unsigned RecoveryWindowSize = 180U;
    static constexpr unsigned RecoveryMaxWindowOverloads = 3U;
    static constexpr unsigned RecoveryBurstClearThreshold = 3U;
    static constexpr unsigned RecoveryCooldownHealthy = 30U;

    unsigned ratio{2}, index{}, ceiling{6}, late{}, good{};
    unsigned late_ratio{};
    std::int64_t previous_pts{};
    // Sliding recovery window over the most recent RecoveryWindowSize effective
    // (Healthy / Overloaded) observations; Neutral events do not enter the window.
    std::array<std::uint64_t, 3> recovery_overload_bits_{};
    static_assert(RecoveryWindowSize <= 64U * 3U);
    unsigned recovery_window_cursor_{};
    unsigned recovery_window_count_{};
    unsigned recovery_window_overloads_{};
    // Auto-match hysteresis & stability state (updated only at safe batch boundaries).
    unsigned pending_ratio{}, pending_streak{}, last_device_max{2}, last_auto_target{};
    std::uint64_t last_sample_gen{};
    bool auto_initialized{}, display_resampled{};
    bool stream_generation_forced{};
    // Sample CPU-backed NV12 without a GPU readback. Ignore small local changes.
    std::array<unsigned char, 16*9> luma{};
    bool sampled{};
    bool scene_cut(const unsigned char* data, std::size_t bytes, unsigned width, unsigned height, int stride) noexcept {
        if (!data || !width || !height || stride<=0 || unsigned(stride)<width ||
            std::uint64_t(stride)*height>bytes) {
            sampled=false;
            return false;
        }
        unsigned changed=0;
        for (unsigned y=0; y<9; ++y) for (unsigned x=0; x<16; ++x) {
            const auto row = (2ULL*y+1)*height/18;
            const auto col = (2ULL*x+1)*width/32;
            auto& prior = luma[y*16+x];
            const auto value = data[row*stride+col];
            changed += std::abs(int(value)-int(prior))>64;
            prior=value;
        }
        return std::exchange(sampled,true) && changed>luma.size()*3/4;
    }
    static unsigned select_exact(unsigned requested, double display_hz, double source_fps,
        unsigned maximum, bool currently_bypassed = true) noexcept {
        const unsigned max_cap = std::clamp(maximum, 2U, 6U);
        if (requested != 0U) return std::clamp(requested, 2U, max_cap);
        if (!std::isfinite(display_hz) || display_hz < 20.0 ||
            !std::isfinite(source_fps) || source_fps < 1.0)
            return std::min(2U, max_cap);
        // Tolerance covers fractional broadcast/display rates (59.94/60, 119.88/120, 299/300).
        const double tol_hz = std::min(std::max(1.2, display_hz * 0.01), source_fps * 0.08);
        const double raw_ratio = display_hz / source_fps;
        const double effective_ratio = (display_hz + tol_hz) / source_fps;
        if (currently_bypassed) {
            // Exit bypass only when display refresh reliably supports at least 2x.
            if (effective_ratio < 2.0 || raw_ratio < 1.94) return 1U;
        } else {
            // Enter bypass with hysteresis so minor source jitter around 2x (e.g. 60-64 fps on 120 Hz)
            // does not flap in and out of bypass.
            if (raw_ratio < 1.82) return 1U;
            if (effective_ratio < 2.0) return 2U;
        }
        // Whole-ratio floor match: NGX DLSS-G evaluates whole batches (1..count) with no
        // per-target-time skipping, so 60->144/165 stays at 2x (lower GPU cost, lower native
        // latency, uniform content phase spacing, and VRR-safe).
        const auto whole = static_cast<unsigned>(std::floor(effective_ratio));
        return std::clamp(whole, 2U, max_cap);
    }
    static unsigned select(unsigned requested, unsigned hz, unsigned source, unsigned maximum) noexcept {
        return select_exact(requested, static_cast<double>(hz),
            static_cast<double>(std::max(1U, source)), maximum, true);
    }
    static unsigned select_with_hysteresis(double display_hz, double source_fps,
        unsigned maximum, unsigned current_ratio) noexcept {
        const unsigned max_cap = std::clamp(maximum, 2U, 6U);
        const bool bypassed = current_ratio <= 1U;
        const unsigned target = select_exact(0U, display_hz, source_fps, max_cap, bypassed);
        if (bypassed || target == 1U || current_ratio < 2U) return target;
        const unsigned clamped_current = std::min(current_ratio, max_cap);
        if (target == clamped_current) return clamped_current;
        const double raw_ratio = display_hz / std::max(1.0, source_fps);
        // Guard against flapping between adjacent integer multipliers (e.g. 59-61 fps on 240/300 Hz).
        if (target + 1U == clamped_current && raw_ratio >= static_cast<double>(clamped_current) - 0.15)
            return clamped_current;
        if (target == clamped_current + 1U && raw_ratio < static_cast<double>(target) - 0.06)
            return clamped_current;
        return target;
    }
    void on_display_change() noexcept {
        display_resampled = true;
        pending_ratio = 0;
        pending_streak = 0;
        last_auto_target = 0;
    }
    // Safe-boundary ratio update. Call only when !interpolation.pending.
    unsigned update_ratio(unsigned requested, double display_hz, bool display_valid,
        double source_fps, bool source_stable, std::uint64_t sample_gen,
        unsigned device_max) noexcept {
        const unsigned effective_max = std::clamp(std::min(device_max, ceiling), 2U, 6U);
        if (requested != 0U) {
            pending_ratio = 0;
            pending_streak = 0;
            last_auto_target = 0;
            auto_initialized = false;
            display_resampled = false;
            last_sample_gen = sample_gen;
            last_device_max = device_max;
            ratio = std::clamp(requested, 2U, effective_max);
            return ratio;
        }
        // Overload backoff or tighter hardware limit applies immediately at batch boundary.
        if (ratio > effective_max) {
            ratio = effective_max;
            pending_ratio = 0;
            pending_streak = 0;
        }
        // When engine finishes loading and raises device_max (e.g. placeholder 2 -> 6),
        // re-evaluate immediately without waiting through full steady-state hysteresis.
        const bool capability_raised = device_max > last_device_max;
        last_device_max = device_max;
        if (capability_raised && ratio >= 2U) {
            const double fps_ref = (source_stable && source_fps > 0.0) ? source_fps : 60.0;
            if (display_valid) {
                const unsigned upgraded = select_exact(0U, display_hz, fps_ref, effective_max, false);
                if (upgraded > ratio) {
                    ratio = upgraded;
                    pending_ratio = 0;
                    pending_streak = 0;
                }
            }
        }

        // Restore only a previously confirmed target. Polls between source samples
        // may see a higher ceiling, but must never confirm a pending FPS change.
        if (auto_initialized && !display_resampled && last_auto_target > ratio)
            ratio = std::min(last_auto_target, effective_max);

        if (!source_stable || source_fps <= 0.0) {
            if (!auto_initialized) {
                ratio = display_valid
                    ? select_exact(0U, display_hz, 60.0, effective_max, true)
                    : std::min(2U, effective_max);
            }
            pending_ratio = 0;
            pending_streak = 0;
            last_sample_gen = sample_gen;
            return ratio;
        }
        const bool new_sample = sample_gen != last_sample_gen;
        if (!new_sample && auto_initialized && !display_resampled) return ratio;
        last_sample_gen = sample_gen;

        // Debounce the display target independently of temporary overload limits.
        const double hz_use = display_valid ? display_hz : 60.0;
        const unsigned uncapped_max = std::clamp(device_max, 2U, 6U);
        const unsigned confirmed = last_auto_target ? last_auto_target : ratio;
        const unsigned candidate = (!auto_initialized || display_resampled)
            ? select_exact(0U, hz_use, source_fps, uncapped_max, true)
            : select_with_hysteresis(hz_use, source_fps, uncapped_max, confirmed);

        // While overloaded we only sample frames the renderer can consume.
        // A 60 fps source sampled at 30 fps must not train a higher target
        // behind the ceiling. Require fresh evidence once that step is allowed.
        const unsigned target = last_auto_target && candidate > confirmed
            ? std::min(candidate, std::max(confirmed, effective_max)) : candidate;
        if (target == confirmed) {
            last_auto_target = target;
            auto_initialized = true;
            display_resampled = false;
            pending_ratio = 0;
            pending_streak = 0;
            return ratio;
        }

        if (!new_sample) return ratio;

        if (target == pending_ratio) ++pending_streak;
        else {
            pending_ratio = target;
            pending_streak = 1U;
        }
        const unsigned required = (!auto_initialized || display_resampled)
            ? 4U
            : ((target == 1U || confirmed == 1U) ? 10U : 12U);
        if (pending_streak >= required) {
            last_auto_target = target;
            ratio = std::min(target, effective_max);
            auto_initialized = true;
            display_resampled = false;
            pending_ratio = 0;
            pending_streak = 0;
        }
        return ratio;
    }
    void require_stream_generation(bool active) noexcept {
        if (active) {
            if (!stream_generation_forced) stream_generation_forced = true;
            if (ratio == 1U) ratio = 2U;
            return;
        }
        if (stream_generation_forced) {
            stream_generation_forced = false;
            // The stream floor is temporary. Re-evaluate auto matching on the
            // next source sample so a bypassed display can return to ratio 1.
            auto_initialized = false;
            last_auto_target = 0;
            display_resampled = true;
            pending_ratio = 0;
            pending_streak = 0;
        }
    }
    void begin(unsigned selected, std::int64_t pts) noexcept {
        ratio=selected;
        index=previous_pts>0 && pts>previous_pts && pts-previous_pts<1'000'000 ? 1U : ratio;
        previous_pts=pts;
    }
    void reset_recovery_window() noexcept {
        recovery_overload_bits_.fill(0ULL);
        recovery_window_cursor_ = 0;
        recovery_window_count_ = 0;
        recovery_window_overloads_ = 0;
        good = 0;
    }
    void push_recovery_sample(bool overloaded) noexcept {
        const unsigned idx = recovery_window_cursor_;
        const unsigned word = idx >> 6U;
        const std::uint64_t mask = 1ULL << (idx & 63U);
        if (recovery_window_count_ >= RecoveryWindowSize) {
            if ((recovery_overload_bits_[word] & mask) != 0ULL) --recovery_window_overloads_;
        } else {
            ++recovery_window_count_;
        }
        if (overloaded) {
            recovery_overload_bits_[word] |= mask;
            ++recovery_window_overloads_;
        } else {
            recovery_overload_bits_[word] &= ~mask;
        }
        recovery_window_cursor_ = (idx + 1U) % RecoveryWindowSize;
    }
    void observe(DlssPerfFeedback feedback) noexcept {
        switch (feedback) {
        case DlssPerfFeedback::Overloaded:
            good = 0;
            if (late_ratio != ratio) late = 0;
            late_ratio = ratio;
            if (++late >= DownshiftLateThreshold && ratio > 2) {
                ceiling = ratio - 1;
                late = 0;
                reset_recovery_window();
            } else {
                if (late > DownshiftLateThreshold) late = DownshiftLateThreshold;
                if (late >= RecoveryBurstClearThreshold) {
                    // Clustered real overload clears recovery credit until load genuinely subsides.
                    reset_recovery_window();
                } else if (ceiling < 6U) {
                    push_recovery_sample(true);
                }
            }
            break;
        case DlssPerfFeedback::Neutral:
            // Pure input-side burst preemption must not downshift ceiling, clear
            // accumulated recovery progress, enter the recovery window, or erase real overload.
            break;
        case DlssPerfFeedback::Healthy:
            late = 0;
            if (good < RecoveryWindowSize) ++good;
            if (ceiling < 6U) {
                push_recovery_sample(false);
                if (recovery_window_count_ >= RecoveryWindowSize &&
                    recovery_window_overloads_ <= RecoveryMaxWindowOverloads &&
                    good >= RecoveryCooldownHealthy) {
                    ceiling = std::min(6U, ceiling + 1U);
                    reset_recovery_window();
                }
            } else {
                good = 0;
            }
            break;
        }
    }
    void observe(bool overloaded) noexcept {
        observe(overloaded ? DlssPerfFeedback::Overloaded : DlssPerfFeedback::Healthy);
    }
};

// Native-frame-first low-latency scheduler for DLSS multi-frame generation.
// Uses absolute monotonic deadlines anchored to effective frame release time,
// separates sustained upstream latency from real backlog bursts, recovers from
// transient GPU spikes under explicit budgets, preserves smooth multi-rate
// display cadence, and maps display target times onto the 100ns media PTS axis.
struct DlssLatencyConfig {
    bool enabled{true};
    double budget_ms{0.0}; // 0 = full-ratio native-first; >0 = explicit deadline budget (ms)
};

// Tracks sustained upstream hold/pipeline latency (e.g., PreviewAudioSync or
// steady decode/network offset) and separates it from sudden backlog bursts.
class UpstreamLatencyTracker {
    std::array<double, 16> window_{};
    std::array<double, 4> recent_high_{};
    unsigned count_{};
    unsigned cursor_{};
    unsigned high_streak_{};
    double baseline_ms_{};

public:
    void reset() noexcept {
        window_.fill(0.0);
        recent_high_.fill(0.0);
        count_ = 0;
        cursor_ = 0;
        high_streak_ = 0;
        baseline_ms_ = 0.0;
    }

    // Observe raw pickup age (ms) and return only the burst backlog above the
    // sustained baseline. Sustained delays (including >100 ms) converge smoothly
    // while 1-3 frame spikes remain flagged as real backlog.
    double observe_burst_ms(double raw_age_ms) noexcept {
        const double age = std::clamp(raw_age_ms, 0.0, 2000.0);
        if (count_ == 0) {
            window_[0] = age;
            count_ = 1;
            cursor_ = 1;
            baseline_ms_ = age;
            high_streak_ = 0;
            return 0.0;
        }
        window_[cursor_] = age;
        cursor_ = (cursor_ + 1U) % static_cast<unsigned>(window_.size());
        if (count_ < window_.size()) ++count_;

        if (age <= baseline_ms_ + 1.0) {
            // Latency dropped (e.g., audio sync reduced or disabled): track down immediately.
            high_streak_ = 0;
            if (age < baseline_ms_) baseline_ms_ = age;
            return std::max(0.0, age - baseline_ms_);
        }

        // Age is above baseline: check whether this is a transient 1-3 frame burst
        // or a sustained step-up (4+ consecutive frames).
        recent_high_[high_streak_ % static_cast<unsigned>(recent_high_.size())] = age;
        ++high_streak_;
        if (high_streak_ >= 4U) {
            const double new_base = *std::min_element(recent_high_.begin(), recent_high_.end());
            baseline_ms_ = new_base;
            for (unsigned i = 0; i < recent_high_.size(); ++i) window_[i] = recent_high_[i];
            count_ = static_cast<unsigned>(recent_high_.size());
            cursor_ = count_ % static_cast<unsigned>(window_.size());
            high_streak_ = 0;
            return std::max(0.0, age - baseline_ms_);
        }

        auto sorted = window_;
        std::sort(sorted.begin(), sorted.begin() + count_);
        const double p20 = sorted[count_ / 5U];
        if (p20 < baseline_ms_) baseline_ms_ = p20;
        return std::max(0.0, age - baseline_ms_);
    }

    [[nodiscard]] double baseline_ms() const noexcept { return baseline_ms_; }
};

// Bounded exponential backoff + hysteresis recovery for explicit budget mode
// when a transient GPU spike pushes estimated_first_ready_ms above budget.
struct DlssBudgetRecovery {
    static constexpr unsigned InitialProbeInterval = 15U;
    static constexpr unsigned MaxProbeInterval = 120U;
    static constexpr unsigned HealthyHysteresis = 2U;

    unsigned consecutive_skips{};
    unsigned probe_interval{InitialProbeInterval};
    unsigned healthy_streak{};
    std::uint64_t probe_count{};

    void reset() noexcept {
        consecutive_skips = 0;
        probe_interval = InitialProbeInterval;
        healthy_streak = 0;
        probe_count = 0;
    }

    // Returns true if this skipped frame should be converted into a controlled
    // non-blocking 2X recovery probe to sample fresh GPU timing.
    bool on_gpu_budget_skip() noexcept {
        healthy_streak = 0;
        ++consecutive_skips;
        if (consecutive_skips >= probe_interval) {
            consecutive_skips = 0;
            ++probe_count;
            probe_interval = std::min(MaxProbeInterval, probe_interval * 2U);
            return true;
        }
        return false;
    }

    void on_normal_generation() noexcept {
        consecutive_skips = 0;
        if (healthy_streak < HealthyHysteresis) ++healthy_streak;
        if (healthy_streak >= HealthyHysteresis) probe_interval = InitialProbeInterval;
    }
};

struct DlssPairPlan {
    using Clock = std::chrono::steady_clock;
    using TimePoint = Clock::time_point;

    TimePoint received_at{};       // Original decode/capture arrival (never mutated)
    TimePoint release_at{};        // Effective scheduling base: max(received_at, present_after)
    TimePoint pair_started{};
    TimePoint original_deadline{};
    TimePoint local_deadline{};    // pair_started + deadline_ms (excludes upstream burst_backlog_ms)
    TimePoint g1_gpu_ready{};
    TimePoint media_window_start{}; // Local steady_clock anchor for pts_prev
    TimePoint media_window_end{};   // Local steady_clock anchor for pts_curr (original_deadline)
    std::int64_t pts_prev{};
    std::int64_t pts_curr{};
    double source_period_ms{16.667};
    double media_span_ms{16.667};
    double display_period_ms{3.333};
    double slot_min_ms{2.7};
    double burst_backlog_ms{0.0};
    unsigned requested_ratio{2};
    unsigned planned_ratio{2};
    unsigned last_presented_idx{0}; // 0 = A, 1..planned_ratio-1 = Gi, planned_ratio = B
    unsigned budget_trimmed{0};
    bool explicit_budget{false};
    bool skip_generation{false};
    bool skip_due_to_gpu_budget{false};
    bool is_recovery_probe{false};
    bool media_pts_valid{false};
    bool active{false};
};

struct DlssNextStep {
    unsigned next_index{}; // 1..planned_ratio-1 for Gi, planned_ratio for native B
    DlssPairPlan::TimePoint due{};
    unsigned skipped_generated{};
    bool expired{};                // Scheduling original_deadline missed (independent of new-frame arrival)
    bool preempted_by_new_frame{}; // Preempted because a newer real native frame arrived
    bool local_expired{};          // Local GPU/Present budget (local_deadline) insufficient for remaining frames
};

class DlssLowLatencyScheduler {
public:
    using Clock = std::chrono::steady_clock;
    using TimePoint = Clock::time_point;

    static Clock::duration from_ms(double ms) noexcept {
        return std::chrono::duration_cast<Clock::duration>(std::chrono::duration<double, std::milli>(ms));
    }

    static double to_ms(Clock::duration d) noexcept {
        return std::chrono::duration<double, std::milli>(d).count();
    }

    // Map a local monotonic target display timestamp onto the 100ns media PTS
    // timeline [pts_prev, pts_curr], returning normalized phase alpha in [0, 1].
    // Never mixes clock domains or cancels out algebraically.
    static double media_alpha_for_display_time(const DlssPairPlan& plan, TimePoint target_display_time) noexcept {
        TimePoint anchor_start = plan.media_window_start;
        if (anchor_start.time_since_epoch().count() == 0) {
            if (plan.release_at.time_since_epoch().count() != 0) anchor_start = plan.release_at;
            else if (plan.received_at.time_since_epoch().count() != 0) anchor_start = plan.received_at;
            else anchor_start = plan.pair_started;
        }
        const double local_offset_ms = std::max(0.0, to_ms(target_display_time - anchor_start));
        const std::int64_t dt_pts_ticks = plan.pts_curr - plan.pts_prev;
        const bool valid_pts = plan.media_pts_valid ||
            (plan.pts_curr > plan.pts_prev && dt_pts_ticks >= 10'000 && dt_pts_ticks <= 2'000'000);
        if (valid_pts) {
            // Convert local steady_clock offset (ms) into 100ns media PTS ticks,
            // then compute normalized progress within [pts_prev, pts_curr].
            const double target_pts = static_cast<double>(plan.pts_prev) + local_offset_ms * 10000.0;
            return std::clamp((target_pts - static_cast<double>(plan.pts_prev)) /
                static_cast<double>(dt_pts_ticks), 0.0, 1.0);
        }
        const double span = std::clamp(plan.media_span_ms > 0.5 ? plan.media_span_ms : plan.source_period_ms, 4.0, 200.0);
        return std::clamp(local_offset_ms / span, 0.0, 1.0);
    }

    static DlssPairPlan plan_pair(
        TimePoint now,
        TimePoint received_at,
        TimePoint present_after,
        TimePoint prev_native_display_at,
        std::int64_t pts_prev,
        std::int64_t pts_curr,
        double source_period_ms,
        double jitter_ms,
        double est_first_ready_ms,
        unsigned display_hz,
        unsigned requested_ratio,
        double busy_rate,
        const DlssLatencyConfig& config,
        UpstreamLatencyTracker* latency_tracker = nullptr,
        DlssBudgetRecovery* budget_recovery = nullptr) noexcept {
        DlssPairPlan plan{};
        plan.active = true;
        plan.pair_started = now;
        plan.received_at = (received_at.time_since_epoch().count() != 0 && received_at <= now)
            ? received_at : now;
        // Separate original receipt time from audio-sync release time without mutating received_at.
        if (present_after.time_since_epoch().count() != 0 && present_after <= now &&
            present_after > plan.received_at) {
            plan.release_at = present_after;
        } else {
            plan.release_at = plan.received_at;
        }

        // Compute raw pickup age relative to release_at, then separate sustained upstream
        // delay from genuine backlog bursts (no arbitrary 100ms cliff reset).
        const double raw_age_ms = std::max(0.0, to_ms(now - plan.release_at));
        const double effective_elapsed_ms = latency_tracker
            ? latency_tracker->observe_burst_ms(raw_age_ms)
            : raw_age_ms;
        plan.burst_backlog_ms = effective_elapsed_ms;
        // Anchor scheduling deadlines to effective scheduling start (now - burst_backlog_ms),
        // preserving exact behavior when burst_backlog_ms == raw_age_ms and eliminating
        // false expiration under sustained audio-sync or fixed upstream latency.
        const TimePoint sched_anchor = now - from_ms(effective_elapsed_ms);

        plan.pts_prev = pts_prev;
        plan.pts_curr = pts_curr;
        plan.source_period_ms = std::clamp(source_period_ms, 4.0, 100.0);
        const std::int64_t dt_pts_ticks = pts_curr - pts_prev;
        plan.media_pts_valid = pts_curr > pts_prev && dt_pts_ticks >= 10'000 && dt_pts_ticks <= 2'000'000;
        plan.media_span_ms = plan.media_pts_valid
            ? static_cast<double>(dt_pts_ticks) / 10000.0
            : plan.source_period_ms;
        plan.display_period_ms = 1000.0 / static_cast<double>(std::max(30U, display_hz));
        plan.requested_ratio = std::clamp(requested_ratio, 2U, 6U);
        plan.planned_ratio = plan.requested_ratio;
        plan.explicit_budget = config.budget_ms > 0.0;

        // Protect physical display cadence: avoid sub-millisecond Present bursts.
        const double cadence_factor = busy_rate > 0.15 ? 1.05 : 0.80;
        plan.slot_min_ms = std::max(2.0, plan.display_period_ms * cadence_factor);
        const double safe_gpu_first = std::clamp(est_first_ready_ms, 1.0, 40.0);
        plan.g1_gpu_ready = now + from_ms(safe_gpu_first);

        const double jitter_guard = std::clamp(jitter_ms * 0.5, 0.25, 1.5);
        // Leave enough margin before the next native frame arrives to avoid pipeline backlog.
        const double max_safe_deadline_ms = std::max(
            plan.display_period_ms,
            plan.source_period_ms - (plan.explicit_budget ? std::max(1.2, jitter_guard) : std::max(0.85, jitter_guard * 0.6)));
        const double ideal_wait_ms = plan.source_period_ms *
            static_cast<double>(plan.requested_ratio - 1U) / static_cast<double>(plan.requested_ratio);

        double deadline_ms = 0.0;
        if (plan.explicit_budget) {
            deadline_ms = std::min(config.budget_ms, max_safe_deadline_ms);
        } else {
            // Full-ratio native-first mode: preserve even cadence across all source rates
            // (24/30/44/60 FPS) while keeping high-ratio 60->300 within the safe period cap.
            const double target_step_ms = plan.source_period_ms / static_cast<double>(plan.requested_ratio);
            const double per_step_min = plan.requested_ratio >= 5 ? 2.15 : std::min(plan.slot_min_ms, 2.25);
            const double full_min_ms = effective_elapsed_ms + safe_gpu_first +
                static_cast<double>(plan.requested_ratio - 1U) * per_step_min;
            // For lower source rates (e.g. 24/30/44 FPS 2X/3X), align B to the midpoint between
            // CPU-submit cadence (ideal_wait_ms) and GPU-completion cadence so neither CPU nor
            // GPU-facing intervals alternate short/long.
            const double cadence_target_ms = (target_step_ms > safe_gpu_first + 2.0)
                ? (ideal_wait_ms + std::min(safe_gpu_first * 0.45, target_step_ms * 0.25))
                : (ideal_wait_ms + 0.3);
            deadline_ms = std::min(max_safe_deadline_ms, std::max(cadence_target_ms, full_min_ms));
        }
        plan.original_deadline = sched_anchor + from_ms(deadline_ms);
        plan.local_deadline = now + from_ms(deadline_ms);
        plan.media_window_end = plan.original_deadline;

        // Anchor the media PTS window [media_window_start, media_window_end] in steady_clock.
        if (prev_native_display_at.time_since_epoch().count() != 0 &&
            prev_native_display_at < plan.original_deadline) {
            const double gap_ms = to_ms(plan.original_deadline - prev_native_display_at);
            if (gap_ms >= plan.media_span_ms * 0.35 && gap_ms <= plan.media_span_ms * 2.2) {
                plan.media_window_start = prev_native_display_at;
            } else {
                plan.media_window_start = sched_anchor;
            }
        } else {
            plan.media_window_start = sched_anchor;
        }

        const double remaining_after_g1_ms = deadline_ms - (effective_elapsed_ms + safe_gpu_first);

        if (plan.explicit_budget) {
            // Pre-trim doomed subframes before NGX batch submission to save GPU work
            // while respecting whole-batch NGX multiplier constraints.
            if (remaining_after_g1_ms < 0.8) {
                const bool has_budget_without_gpu = (deadline_ms - effective_elapsed_ms) >= 1.5;
                if (has_budget_without_gpu && budget_recovery && budget_recovery->on_gpu_budget_skip()) {
                    // Controlled non-blocking 2X recovery probe after consecutive GPU-budget skips.
                    plan.skip_generation = false;
                    plan.skip_due_to_gpu_budget = false;
                    plan.is_recovery_probe = true;
                    plan.planned_ratio = 2U;
                    plan.budget_trimmed = plan.requested_ratio > 2U ? (plan.requested_ratio - 2U) : 0U;
                } else {
                    plan.skip_generation = true;
                    plan.skip_due_to_gpu_budget = has_budget_without_gpu;
                    plan.planned_ratio = 1U;
                    plan.budget_trimmed = plan.requested_ratio - 1U;
                }
            } else {
                if (budget_recovery) budget_recovery->on_normal_generation();
                const unsigned fit_gen = std::max(1U, static_cast<unsigned>(
                    std::floor((remaining_after_g1_ms + plan.slot_min_ms * 0.30) / plan.slot_min_ms)));
                plan.planned_ratio = std::clamp(fit_gen + 1U, 2U, plan.requested_ratio);
                plan.budget_trimmed = plan.requested_ratio > plan.planned_ratio
                    ? (plan.requested_ratio - plan.planned_ratio) : 0U;
            }
        } else {
            // In full-ratio mode, only skip generation if there is genuine burst backlog
            // above the steady upstream baseline; never stall on sustained audio sync.
            if (effective_elapsed_ms >= max_safe_deadline_ms * 0.85) {
                plan.skip_generation = true;
                plan.planned_ratio = 1U;
                plan.budget_trimmed = 0;
            }
        }
        return plan;
    }

    // Backwards-compatible overload for existing unit tests and callers without
    // present_after / prev_native_display_at / tracker / recovery parameters.
    static DlssPairPlan plan_pair(
        TimePoint now,
        TimePoint received_at,
        std::int64_t pts_prev,
        std::int64_t pts_curr,
        double source_period_ms,
        double jitter_ms,
        double est_first_ready_ms,
        unsigned display_hz,
        unsigned requested_ratio,
        double busy_rate,
        const DlssLatencyConfig& config) noexcept {
        return plan_pair(now, received_at, TimePoint{}, TimePoint{},
            pts_prev, pts_curr, source_period_ms, jitter_ms,
            est_first_ready_ms, display_hz, requested_ratio, busy_rate, config,
            nullptr, nullptr);
    }

    // Choose the best next subframe index (1..planned_ratio-1) or native endpoint
    // (planned_ratio) and its absolute presentation time, strictly advancing forward.
    static DlssNextStep select_next(
        const DlssPairPlan& plan,
        TimePoint now,
        bool is_async,
        bool new_native_arrived,
        TimePoint new_native_received_at) noexcept {
        DlssNextStep step{};
        const unsigned M = plan.planned_ratio;
        const unsigned last = plan.last_presented_idx;
        const unsigned total_gen = M > 1 ? (M - 1U) : 0U;
        const unsigned avail_gen = last < total_gen ? (total_gen - last) : 0U;

        const auto local_dl = plan.local_deadline.time_since_epoch().count() != 0
            ? plan.local_deadline : plan.original_deadline;

        if (avail_gen == 0) {
            // All chosen intermediate frames are done; schedule native endpoint B.
            step.next_index = M;
            if (new_native_arrived) {
                step.due = now;
                step.preempted_by_new_frame = true;
                return step;
            }
            const auto anchor = (is_async && last == 1 && plan.g1_gpu_ready > now) ? plan.g1_gpu_ready : now;
            // Never queue native B ahead of G1's GPU completion + minimum display separation,
            // while honoring original_deadline so 24/30/44/60 FPS keep uniform cadence and
            // high-ratio (e.g. 5X) finishes B promptly on deadline after G4.
            const double min_sep = plan.explicit_budget
                ? std::min(plan.slot_min_ms * 0.75, 2.0)
                : (last > 1U ? 1.35 : std::max(1.5, std::min(plan.slot_min_ms, 2.3)));
            const auto earliest = anchor + from_ms(min_sep);
            if (plan.original_deadline > earliest) {
                step.due = std::max(now, plan.original_deadline);
            } else if (anchor >= plan.original_deadline) {
                step.due = std::max(now, anchor + from_ms(last > 1U ? 1.25 : 1.5));
            } else {
                step.due = std::max(now, earliest);
            }
            return step;
        }

        const auto anchor = (is_async && last == 1 && plan.g1_gpu_ready > now) ? plan.g1_gpu_ready : now;
        const double rem_ms = to_ms(plan.original_deadline - anchor);
        const double local_rem_ms = to_ms(local_dl - anchor);
        // The same slot test applies to preemption and normal scheduling. Reserve
        // one slot for native B even when the absolute deadline is still ahead.
        const auto slots = [&](double remaining) -> unsigned {
            const double slot = plan.explicit_budget ? plan.slot_min_ms
                : std::min(plan.slot_min_ms, std::max(1.20, remaining / (avail_gen + 1U)));
            if (slot <= 0.0 || remaining <= slot * (plan.explicit_budget ? 0.55 : 0.40)) return 0U;
            const auto count = static_cast<unsigned>(std::floor(
                remaining / slot + (plan.explicit_budget ? 0.15 : 0.25)));
            return count > 1U ? count - 1U : 0U;
        };
        const unsigned max_gen_slots = slots(rem_ms);
        const unsigned local_max_gen_slots = slots(local_rem_ms);
        step.local_expired = local_max_gen_slots == 0U;
        if (new_native_arrived || !max_gen_slots) {
            (void)new_native_received_at;
            step.next_index = M;
            step.due = new_native_arrived ? now : std::max(now, plan.original_deadline);
            step.skipped_generated = avail_gen;
            step.preempted_by_new_frame = new_native_arrived;
            step.expired = !max_gen_slots;
            return step;
        }

        if (max_gen_slots >= avail_gen) {
            // Enough budget to present every remaining generated frame in order.
            step.next_index = last + 1U;
            step.due = anchor + from_ms(rem_ms / static_cast<double>(avail_gen + 1U));
            return step;
        }

        // Budget-aware media-time subframe selection (e.g. A -> G2 -> G3 -> B):
        // Map the next local steady_clock display slot onto the 100ns media PTS
        // timeline [pts_prev, pts_curr] and pick the nearest strictly-advancing index.
        const unsigned k_rem = max_gen_slots;
        const auto target_due = anchor + from_ms(rem_ms / static_cast<double>(k_rem + 1U));
        const double alpha_target = media_alpha_for_display_time(plan, target_due);

        const unsigned min_idx = last + 1U;
        const unsigned max_idx = M - k_rem; // ensure room for subsequent strictly increasing frames
        const auto ideal_idx = static_cast<long>(std::lround(alpha_target * static_cast<double>(M)));
        const unsigned chosen = static_cast<unsigned>(std::clamp<long>(ideal_idx, min_idx, max_idx));
        step.next_index = chosen;
        step.skipped_generated = chosen - min_idx;
        step.due = target_due;
        if (!plan.explicit_budget && step.skipped_generated > 0 && local_max_gen_slots < avail_gen) {
            step.local_expired = true;
        }
        return step;
    }

    // Select the first intermediate frame index when a full batch is already
    // generated or when deciding which index to present first.
    static unsigned select_initial_index(const DlssPairPlan& plan, TimePoint now) noexcept {
        if (plan.skip_generation || plan.planned_ratio < 2) return plan.planned_ratio;
        const double rem_ms = to_ms(plan.original_deadline - plan.g1_gpu_ready);
        const unsigned M = plan.planned_ratio;
        const unsigned total_gen = M - 1U;
        if (!plan.explicit_budget || total_gen <= 1) return 1U;
        const unsigned k_fit = static_cast<unsigned>(std::floor((rem_ms + plan.slot_min_ms * 0.25) / plan.slot_min_ms));
        if (k_fit == 0) return M;
        if (k_fit >= total_gen) return 1U;
        // Map first ready display time onto the 100ns media PTS timeline [pts_prev, pts_curr].
        const auto first_display = std::max(now, plan.g1_gpu_ready);
        const double alpha = media_alpha_for_display_time(plan, first_display);
        const auto ideal = static_cast<long>(std::lround(alpha * static_cast<double>(M)));
        return static_cast<unsigned>(std::clamp<long>(ideal, 1L, static_cast<long>(M - k_fit)));
    }
};

} // namespace iPhoneMirror::renderer::detail
