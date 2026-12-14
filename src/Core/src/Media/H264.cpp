#include "Media/H264.h"

#include <algorithm>
#include <limits>
#include <stdexcept>

namespace iPhoneMirror::h264 {
namespace {

std::uint32_t read_length(std::span<const std::uint8_t> bytes, std::uint8_t width) {
    std::uint32_t result{};
    for (std::uint8_t index = 0; index < width; ++index) result = (result << 8U) | bytes[index];
    return result;
}

template <typename Visitor>
void visit_nalus(std::span<const std::uint8_t> sample, std::uint8_t width, Visitor&& visitor) {
    if (width < 1 || width > 4) throw std::invalid_argument("AVCC length field must be 1..4 bytes");
    std::size_t offset{};
    while (offset < sample.size()) {
        if (sample.size() - offset < width) throw std::runtime_error("truncated AVCC NAL length");
        const auto length = read_length(sample.subspan(offset, width), width);
        offset += width;
        if (length == 0 || length > sample.size() - offset) throw std::runtime_error("invalid AVCC NAL length");
        visitor(sample.subspan(offset, length));
        offset += length;
    }
}

} // namespace

std::optional<SampleFormat> sample_format_from_sps(std::span<const std::uint8_t> sps) noexcept {
    try {
        if (sps.size() < 4 || (sps[0] & 31U) != 7) return std::nullopt;
        const auto profile = sps[1];
        if (profile != 100 && profile != 110 && profile != 122 && profile != 244 &&
            profile != 44 && profile != 83 && profile != 86 && profile != 118 &&
            profile != 128 && profile != 138 && profile != 139 && profile != 134 && profile != 135)
            return SampleFormat{};
        std::vector<std::uint8_t> rbsp;
        for (std::size_t i = 4; i < sps.size(); ++i) {
            if (sps[i] == 3 && i >= 2 && sps[i - 1] == 0 && sps[i - 2] == 0) continue;
            rbsp.push_back(sps[i]);
        }
        std::size_t position{};
        const auto bit = [&]() -> unsigned {
            if (position >= rbsp.size() * 8) throw std::runtime_error("truncated SPS");
            const auto value = (rbsp[position / 8] >> (7 - position % 8)) & 1U;
            ++position;
            return value;
        };
        const auto ue = [&]() -> unsigned {
            unsigned zeros{};
            while (!bit()) if (++zeros > 16) throw std::runtime_error("oversized SPS value");
            unsigned value = 1;
            for (unsigned n = 0; n < zeros; ++n) value = (value << 1U) | bit();
            return value - 1;
        };
        (void)ue(); // seq_parameter_set_id
        const auto chroma = ue();
        if (chroma > 3) return std::nullopt;
        if (chroma == 3) (void)bit(); // separate_colour_plane_flag
        const auto luma = ue(), color = ue();
        if (luma > 6 || color > 6) return std::nullopt;
        return SampleFormat{static_cast<std::uint8_t>(chroma),
            static_cast<std::uint8_t>(8 + luma), static_cast<std::uint8_t>(8 + color)};
    } catch (...) {
        return std::nullopt;
    }
}

std::vector<std::uint8_t> avcc_to_annex_b(std::span<const std::uint8_t> sample, std::uint8_t length_field_bytes) {
    std::vector<std::uint8_t> output;
    output.reserve(sample.size() + 32);
    visit_nalus(sample, length_field_bytes, [&output](std::span<const std::uint8_t> nalu) {
        output.insert(output.end(), {0, 0, 0, 1});
        output.insert(output.end(), nalu.begin(), nalu.end());
    });
    return output;
}

std::size_t slice_count_avcc(std::span<const std::uint8_t> sample, std::uint8_t length_field_bytes) {
    std::size_t slices{};
    visit_nalus(sample, length_field_bytes, [&](std::span<const std::uint8_t> nalu) {
        const auto type = nalu.front() & 0x1fU;
        if (type == 1 || type == 5) ++slices;
    });
    return slices;
}

bool is_keyframe_avcc(std::span<const std::uint8_t> sample, std::uint8_t length_field_bytes) {
    bool keyframe{};
    visit_nalus(sample, length_field_bytes, [&keyframe](std::span<const std::uint8_t> nalu) {
        const auto type = nalu.front() & 0x1fU;
        if (type == 5) keyframe = true;
    });
    return keyframe;
}

bool has_unlisted_parameter_sets(std::span<const std::uint8_t> sample,
    std::uint8_t length_field_bytes,
    const std::vector<std::vector<std::uint8_t>>& sps,
    const std::vector<std::vector<std::uint8_t>>& pps) {
    bool unlisted{};
    visit_nalus(sample, length_field_bytes, [&](std::span<const std::uint8_t> nalu) {
        const auto type = nalu.front() & 0x1fU;
        if (unlisted || (type != 7 && type != 8)) return;
        const auto& declared = type == 7 ? sps : pps;
        unlisted = std::ranges::none_of(declared, [nalu](const auto& parameter_set) {
            return std::ranges::equal(nalu, parameter_set);
        });
    });
    return unlisted;
}

void append_parameter_sets_avcc(std::span<const std::uint8_t> sample,
    std::uint8_t length_field_bytes, std::vector<std::uint8_t>& output) {
    constexpr std::size_t MaxRecoveryParameterBytes = 256U * 1024U;
    if (length_field_bytes < 1 || length_field_bytes > 4) return;
    std::vector<std::uint8_t> parameters;
    const auto append = [length_field_bytes](std::vector<std::uint8_t>& target,
        std::span<const std::uint8_t> records) {
        if (records.size() > MaxRecoveryParameterBytes) return;
        // Recovery may span many packets. Prefer recent complete records
        // and keep the header history independently bounded.
        const auto limit = MaxRecoveryParameterBytes - records.size();
        if (target.size() > limit) {
            const auto keep = std::min(limit, MaxRecoveryParameterBytes / 2U);
            std::size_t offset{};
            while (target.size() - offset > keep) {
                const auto length = read_length(std::span(target).subspan(offset), length_field_bytes);
                offset += length_field_bytes + static_cast<std::size_t>(length);
            }
            target.erase(target.begin(), target.begin() + offset);
        }
        target.insert(target.end(), records.begin(), records.end());
    };
    try {
        visit_nalus(sample, length_field_bytes, [&](std::span<const std::uint8_t> nalu) {
            const auto type = nalu.front() & 0x1fU;
            if (type == 7 || type == 8)
                append(parameters, {nalu.data() - length_field_bytes, nalu.size() + length_field_bytes});
        });
    } catch (const std::runtime_error&) {
        return;
    }
    if (!parameters.empty()) append(output, parameters);
}

} // namespace iPhoneMirror::h264

