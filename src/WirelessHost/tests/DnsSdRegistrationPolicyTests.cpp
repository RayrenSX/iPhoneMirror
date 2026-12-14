#include "DnsSdRegistrationPolicy.h"
#include "DnsSdAdvertisementPolicy.h"

#include <array>
#include <cstdint>
#include <iostream>
#include <limits>
#include <string_view>

namespace {

std::wstring_view property_value(
    const iPhoneMirror::wireless::DnsSdProperties& properties,
    std::wstring_view key) {
    const auto property = std::ranges::find_if(properties,
        [key](const auto& item) { return item.first == key; });
    return property == properties.end() ? std::wstring_view{} : property->second;
}

bool has_property(const iPhoneMirror::wireless::DnsSdProperties& properties,
    std::wstring_view key, std::wstring_view expected) {
    return property_value(properties, key) == expected;
}

} // namespace

int main() {
    constexpr auto diagnostic_flag = L"IPHONE_MIRROR_DIAGNOSTIC_MIRROR_AVC_ONLY";
    constexpr auto mode_variable = L"IPHONE_MIRROR_AIRPLAY_MODE";
    SetEnvironmentVariableW(diagnostic_flag, nullptr);
    SetEnvironmentVariableW(mode_variable, L"mirror");
    for (const auto* value : {L"0", L"true", L"yes", L"01", L"1 ", L""}) {
        SetEnvironmentVariableW(diagnostic_flag, value);
        if (iphone_mirror_mirror_features_high() != 0x400U) {
            std::cerr << "Only exact diagnostic value 1 may disable mirror multicodec\n";
            return 1;
        }
    }
    SetEnvironmentVariableW(diagnostic_flag, L"1");
    for (const auto* mode : {L"mirror", L"combined"}) {
        SetEnvironmentVariableW(mode_variable, mode);
        if (iphone_mirror_mirror_features_high() != 0U) return 1;
        for (const auto service : {"_airplay._tcp", "_raop._tcp"}) {
            iPhoneMirror::wireless::DnsSdProperties properties;
            iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
                service, std::wstring_view(mode) == L"combined", L"00:11:22:33:44:55", L"", properties, false);
            const auto key = std::string_view(service) == "_airplay._tcp" ? L"features" : L"ft";
            if (!has_property(properties, key, iPhoneMirror::wireless::AvcOnlyMirroringFeatures)) {
                std::cerr << "Mirror diagnostic DNS-SD high word disagrees with global features\n";
                return 1;
            }
        }
    }
    SetEnvironmentVariableW(mode_variable, L"media");
    if (iphone_mirror_mirror_features_high() != 0x400U) return 1;
    for (const auto service : {"_airplay._tcp", "_raop._tcp"}) {
        iPhoneMirror::wireless::DnsSdProperties properties;
        iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
            service, true, L"00:11:22:33:44:55", L"", properties, true);
        const auto key = std::string_view(service) == "_airplay._tcp" ? L"features" : L"ft";
        if (!has_property(properties, key, iPhoneMirror::wireless::MediaCastFeatures)) {
            std::cerr << "Mirror diagnostic must never change media receiver features\n";
            return 1;
        }
    }
    SetEnvironmentVariableW(diagnostic_flag, nullptr);
    SetEnvironmentVariableW(mode_variable, nullptr);
    constexpr auto no_audio_flag = L"IPHONE_MIRROR_DIAGNOSTIC_MIRROR_NO_AUDIO";
    SetEnvironmentVariableW(no_audio_flag, L"1");
    for (const auto* mode : {L"mirror", L"combined", L"media"}) {
        SetEnvironmentVariableW(mode_variable, mode);
        const auto media = std::wstring_view(mode) == L"media";
        for (const auto service : {"_airplay._tcp", "_raop._tcp"}) {
            iPhoneMirror::wireless::DnsSdProperties properties;
            iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
                service, media, L"00:11:22:33:44:55", L"", properties);
            const auto key = std::string_view(service) == "_airplay._tcp" ? L"features" : L"ft";
            const auto expected = media ? L"0x5A7FFE73,0x0" : L"0x5A7FFCE6,0x400";
            if (!has_property(properties, key, expected)) {
                std::cerr << "No-audio diagnostic must clear only the mirror audio bit\n";
                return 1;
            }
        }
    }
    constexpr auto video_only_flag = L"IPHONE_MIRROR_DIAGNOSTIC_VIDEO_ONLY_CAPABILITIES";
    SetEnvironmentVariableW(video_only_flag, L"1");
    SetEnvironmentVariableW(mode_variable, L"mirror");
    if (iPhoneMirror::wireless::mirroring_features() != L"0x5A7FFCE6,0x400") return 1;
    SetEnvironmentVariableW(mode_variable, L"media");
    if (iphone_mirror_diagnostic_video_only_capabilities()) return 1;
    SetEnvironmentVariableW(video_only_flag, nullptr);
    SetEnvironmentVariableW(no_audio_flag, nullptr);
    SetEnvironmentVariableW(mode_variable, nullptr);
    for (const auto service : {"_airplay._tcp", "_raop._tcp"}) {
        iPhoneMirror::wireless::DnsSdProperties combined;
        iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
            service, true, L"00:11:22:33:44:55", L"", combined, false);
        const auto key = std::string_view(service) == "_airplay._tcp" ? L"features" : L"ft";
        if (!has_property(combined, key, iPhoneMirror::wireless::MirroringFeatures)) {
            std::cerr << "Combined receiver advertised unsupported video handoff\n";
            return 1;
        }
    }
    constexpr std::array cases{
        std::array{std::uint32_t{0}, std::uint32_t{7},
            iPhoneMirror::wireless::DnsSdAllInterfaces},
        std::array{std::uint32_t{0}, std::uint32_t{0}, std::uint32_t{0}},
        std::array{std::uint32_t{3}, std::uint32_t{0}, std::uint32_t{3}},
        std::array{std::uint32_t{21}, std::uint32_t{42},
            iPhoneMirror::wireless::DnsSdAllInterfaces},
        std::array{std::uint32_t{24}, std::uint32_t{24},
            iPhoneMirror::wireless::DnsSdAllInterfaces},
        std::array{std::uint32_t{4}, std::uint32_t{24},
            iPhoneMirror::wireless::DnsSdAllInterfaces},
        std::array{std::numeric_limits<std::uint32_t>::max(),
            std::uint32_t{0}, std::numeric_limits<std::uint32_t>::max()},
    };

    for (const auto& [requested, preferred, expected] : cases) {
        if (iPhoneMirror::wireless::dns_sd_registration_interface(
                requested, preferred) != expected) {
            std::cerr << "aggregate DNS-SD registration lost an eligible interface\n";
            return 1;
        }
    }

    if (iPhoneMirror::wireless::dns_sd_native_interface(
            iPhoneMirror::wireless::DnsSdAllInterfaces) != 0 ||
        iPhoneMirror::wireless::dns_sd_native_interface(17) != 17) {
        std::cerr << "all-interface DNS-SD sentinel was not mapped correctly\n";
        return 1;
    }

    iPhoneMirror::wireless::DnsSdRegistrationLeases leases;
    const auto first = leases.acquire(100, 7);
    if (!first.first || !first.owner || leases.size() != 1 ||
        leases.owner() != 100 || leases.owner_interface() != 7) {
        std::cerr << "first DNS-SD reference did not become the owner\n";
        return 1;
    }
    const auto duplicate = leases.acquire(200, 42);
    if (duplicate.first || duplicate.owner || leases.size() != 2 ||
        leases.owner() != 100 || leases.owner_interface() != 7) {
        std::cerr << "duplicate DNS-SD reference changed ownership\n";
        return 1;
    }
    const auto repeated = leases.acquire(200, 99);
    if (repeated.first || repeated.owner || leases.size() != 2) {
        std::cerr << "repeated DNS-SD lease id was inserted twice\n";
        return 1;
    }
    const auto unknown_release = leases.release(999);
    if (unknown_release.known || leases.size() != 2) {
        std::cerr << "unknown DNS-SD release changed the live leases\n";
        return 1;
    }
    const auto owner_release = leases.release(100);
    if (!owner_release.known || owner_release.last ||
        !owner_release.owner_released || owner_release.new_owner != 200 ||
        owner_release.new_owner_interface != 42 || leases.size() != 1) {
        std::cerr << "owner release dropped the shared registration\n";
        return 1;
    }
    const auto final_release = leases.release(200);
    if (!final_release.known || !final_release.last ||
        final_release.new_owner != 0 || leases.size() != 0 ||
        leases.owner() != 0 || leases.owner_interface() != 0) {
        std::cerr << "last DNS-SD reference did not close the lease\n";
        return 1;
    }

    iPhoneMirror::wireless::DnsSdRegistrationLeases pending;
    pending.acquire(300, 0);
    pending.acquire(301, 0);
    pending.assign_missing_interfaces(19);
    if (pending.owner_interface() != 19) {
        std::cerr << "pending DNS-SD leases did not adopt a recovered interface\n";
        return 1;
    }

    constexpr std::wstring_view device_id = L"02:AA:BB:CC:DD:EE";
    using iPhoneMirror::wireless::airplay_service_port;
    using iPhoneMirror::wireless::publish_raop;
    if (!publish_raop(L"mirror", false, false) ||
        publish_raop(L"mirror", true, false) ||
        !publish_raop(L"mirror", true, true) ||
        !publish_raop(L"combined", false, false) ||
        !publish_raop(L"media", true, false)) {
        std::cerr << "RAOP discovery must track audio availability in each receiver mode\n";
        return 1;
    }
    if (airplay_service_port(L"combined", 7001, 5001) != 5001 ||
        airplay_service_port(L"mirror", 7001, 5001) != 5001 ||
        airplay_service_port(L"media", 7001, 5001) != 7001 ||
        airplay_service_port(L"combined", 7001, 0) != 7001) {
        std::cerr << "AirPlay service must route session negotiation to RTSP\n";
        return 1;
    }
    constexpr std::wstring_view public_key =
        L"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    iPhoneMirror::wireless::DnsSdProperties mirror_airplay{
        {L"features", L"legacy"}, {L"deviceid", L"old"}};
    iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
        "_airplay._tcp", false, device_id, public_key, mirror_airplay);
    if (!has_property(mirror_airplay, L"features",
            iPhoneMirror::wireless::MirroringFeatures) ||
        !has_property(mirror_airplay, L"deviceid", device_id)) {
        std::cerr << "mirror DNS-SD TXT policy did not apply the stable profile\n";
        return 1;
    }

    iPhoneMirror::wireless::DnsSdProperties combined_airplay;
    iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
        "_airplay._tcp", true, device_id, public_key, combined_airplay);
    if (!has_property(combined_airplay, L"features",
            iPhoneMirror::wireless::MediaCastFeatures) ||
        !has_property(combined_airplay, L"deviceid", device_id) ||
        !has_property(combined_airplay, L"model",
            iPhoneMirror::wireless::LegacyAirPlayModel) ||
        !has_property(combined_airplay, L"srcvers",
            iPhoneMirror::wireless::LegacyAirPlayVersion) ||
        !has_property(combined_airplay, L"pi",
            iPhoneMirror::wireless::AirPlayPairingIdentity) ||
        !has_property(combined_airplay, L"pk", public_key) ||
        !has_property(combined_airplay, L"pw", L"false")) {
        std::cerr << "combined AirPlay DNS-SD TXT policy is incomplete\n";
        return 1;
    }

    iPhoneMirror::wireless::DnsSdProperties combined_raop;
    iPhoneMirror::wireless::apply_dns_sd_advertisement_policy(
        "_raop._tcp", true, device_id, public_key, combined_raop);
    if (!has_property(combined_raop, L"ft",
            iPhoneMirror::wireless::MediaCastFeatures) ||
        !has_property(combined_raop, L"am",
            iPhoneMirror::wireless::LegacyAirPlayModel) ||
        !has_property(combined_raop, L"vs",
            iPhoneMirror::wireless::LegacyAirPlayVersion) ||
        !has_property(combined_raop, L"pk", public_key) ||
        !has_property(combined_raop, L"vv", L"2") ||
        !has_property(combined_raop, L"cn", L"0,1,2,3") ||
        !has_property(combined_raop, L"rhd", L"5.6.0.0")) {
        std::cerr << "combined RAOP DNS-SD TXT policy is incomplete\n";
        return 1;
    }

    iPhoneMirror::wireless::DnsSdCompletionGate completion;
    if (!completion.try_claim_cancel() || completion.try_claim_callback() ||
        completion.callback_started()) {
        std::cerr << "DNS-SD cancellation completion gate was not exclusive\n";
        return 1;
    }
    iPhoneMirror::wireless::DnsSdCompletionGate callback_completion;
    if (!callback_completion.try_claim_callback() ||
        callback_completion.try_claim_cancel() ||
        !callback_completion.callback_started()) {
        std::cerr << "DNS-SD callback completion gate was not exclusive\n";
        return 1;
    }

    std::cout << "DNS-SD interface selection and lease lifecycle passed\n";
    return 0;
}
