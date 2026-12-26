add_library(iPhoneMirror.DnsSdShim SHARED DnsSdShim.cpp DnsSdShim.def)
target_compile_definitions(iPhoneMirror.DnsSdShim PRIVATE
    UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX
    WINVER=0x0A00 _WIN32_WINNT=0x0A00)
target_compile_options(iPhoneMirror.DnsSdShim PRIVATE
    /W4 /permissive- /utf-8 /EHsc)
target_link_libraries(iPhoneMirror.DnsSdShim PRIVATE dnsapi iphlpapi ws2_32)
set_target_properties(iPhoneMirror.DnsSdShim PROPERTIES
    PREFIX ""
    OUTPUT_NAME "dnssd")

add_library(iPhoneMirror.MusicRemote STATIC MusicRemote.cpp)
target_compile_definitions(iPhoneMirror.MusicRemote PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
target_compile_options(iPhoneMirror.MusicRemote PRIVATE /W4 /permissive- /utf-8 /EHsc)
target_link_libraries(iPhoneMirror.MusicRemote PRIVATE ws2_32 dnsapi)

add_executable(iPhoneMirror.WirelessHost WirelessHost.cpp DlnaRenderer.cpp)
add_dependencies(iPhoneMirror.WirelessHost iPhoneMirror.DnsSdShim)
target_link_libraries(iPhoneMirror.WirelessHost PRIVATE iPhoneMirror.MusicRemote bcrypt ws2_32 winhttp iphlpapi)

target_compile_definitions(iPhoneMirror.WirelessHost PRIVATE
    UNICODE
    _UNICODE
    WIN32_LEAN_AND_MEAN
    NOMINMAX
)

target_compile_options(iPhoneMirror.WirelessHost PRIVATE
    /W4
    /permissive-
    /utf-8
    /EHsc
)

set_target_properties(iPhoneMirror.WirelessHost PROPERTIES
    OUTPUT_NAME "iPhoneMirror.WirelessHost"
)

foreach(runtime IN ITEMS
    airplay2dll.dll
    avcodec-58.dll
    avutil-56.dll
    swresample-3.dll
    swscale-5.dll)
    add_custom_command(TARGET iPhoneMirror.WirelessHost POST_BUILD
        COMMAND ${CMAKE_COMMAND} -E copy_if_different
            ${PROJECT_SOURCE_DIR}/third_party/airplay-server/bin/x64/${runtime}
            $<TARGET_FILE_DIR:iPhoneMirror.WirelessHost>/${runtime})
endforeach()

add_custom_command(TARGET iPhoneMirror.WirelessHost POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
        $<TARGET_FILE:iPhoneMirror.DnsSdShim>
        $<TARGET_FILE_DIR:iPhoneMirror.WirelessHost>/dnssd.dll)

install(TARGETS iPhoneMirror.WirelessHost iPhoneMirror.DnsSdShim
    RUNTIME DESTINATION Wireless)

if(IPHONEMIRROR_BUILD_TESTS)
    # Non-installed host for the loopback-only test library. No runtime switch
    # can opt production into the fixture's alternate legacy port or DNS API.
    add_executable(iPhoneMirror.WirelessHost.Fixture WirelessHost.cpp DlnaRenderer.cpp)
    target_compile_definitions(iPhoneMirror.WirelessHost.Fixture PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX IPHONEMIRROR_RECEIVER_FIXTURE=1)
    target_compile_options(iPhoneMirror.WirelessHost.Fixture PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.WirelessHost.Fixture PRIVATE
        iPhoneMirror.MusicRemote bcrypt ws2_32 winhttp iphlpapi)
    add_executable(iPhoneMirror.ReceiverPorts.Tests tests/ReceiverPortsTests.cpp)
    target_compile_definitions(iPhoneMirror.ReceiverPorts.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.ReceiverPorts.Tests PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.ReceiverPorts.Tests PRIVATE iphlpapi ws2_32)
    add_test(NAME ReceiverPortsTests COMMAND iPhoneMirror.ReceiverPorts.Tests)
    set_tests_properties(ReceiverPortsTests PROPERTIES TIMEOUT 20)
    add_executable(iPhoneMirror.NativeReceiverStartup.Tests tests/NativeReceiverStartupTests.cpp)
    target_compile_definitions(iPhoneMirror.NativeReceiverStartup.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.NativeReceiverStartup.Tests PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.NativeReceiverStartup.Tests PRIVATE ws2_32)
    set(IPHONEMIRROR_AIRPLAY_TEST_DLL "" CACHE FILEPATH "Rebuilt airplay2dll.dll next to runtime dependencies")
    if(NOT IPHONEMIRROR_AIRPLAY_TEST_DLL)
        set(IPHONEMIRROR_AIRPLAY_TEST_DLL "${PROJECT_SOURCE_DIR}/third_party/airplay-server/bin/x64/airplay2dll.dll")
    endif()
    add_test(NAME NativeReceiverStartupTests COMMAND iPhoneMirror.NativeReceiverStartup.Tests
        "${IPHONEMIRROR_AIRPLAY_TEST_DLL}")
    set_tests_properties(NativeReceiverStartupTests PROPERTIES TIMEOUT 30)
    add_executable(iPhoneMirror.MusicRemote.Tests tests/MusicRemoteTests.cpp)
    target_compile_definitions(iPhoneMirror.MusicRemote.Tests PRIVATE UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.MusicRemote.Tests PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.MusicRemote.Tests PRIVATE ws2_32 dnsapi)
    add_test(NAME MusicRemoteTests COMMAND iPhoneMirror.MusicRemote.Tests)
    set_tests_properties(MusicRemoteTests PROPERTIES TIMEOUT 15)

    add_executable(iPhoneMirror.DlnaHttpRequest.Tests tests/DlnaHttpRequestTests.cpp)
    target_compile_definitions(iPhoneMirror.DlnaHttpRequest.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.DlnaHttpRequest.Tests PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.DlnaHttpRequest.Tests PRIVATE ws2_32 winhttp)
    add_test(NAME DlnaHttpRequestTests COMMAND iPhoneMirror.DlnaHttpRequest.Tests)
    set_tests_properties(DlnaHttpRequestTests PROPERTIES TIMEOUT 15)

    add_executable(iPhoneMirror.AirPlayProtocol.Tests tests/AirPlayProtocolTests.c)
    set_source_files_properties(tests/AirPlayProtocolTests.c PROPERTIES LANGUAGE CXX)
    add_test(NAME AirPlayProtocolTests COMMAND iPhoneMirror.AirPlayProtocol.Tests)
    add_executable(iPhoneMirror.DlnaStartupRecovery.Tests tests/DlnaStartupRecoveryTests.cpp)
    target_include_directories(iPhoneMirror.DlnaStartupRecovery.Tests PRIVATE ${CMAKE_CURRENT_SOURCE_DIR})
    target_compile_definitions(iPhoneMirror.DlnaStartupRecovery.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.DlnaStartupRecovery.Tests PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.DlnaStartupRecovery.Tests PRIVATE ws2_32)
    add_dependencies(iPhoneMirror.DlnaStartupRecovery.Tests
        iPhoneMirror.WirelessHost.Fixture iPhoneMirror.WirelessHost.Stub)
    add_test(NAME DlnaStartupRecoveryTests COMMAND iPhoneMirror.DlnaStartupRecovery.Tests
        $<TARGET_FILE:iPhoneMirror.WirelessHost.Fixture> $<TARGET_FILE:iPhoneMirror.WirelessHost.Stub>)
    set_tests_properties(DlnaStartupRecoveryTests PROPERTIES TIMEOUT 25)
    add_executable(iPhoneMirror.IpcWriter.Tests
        tests/IpcWriterTests.cpp DlnaRenderer.cpp)
    target_compile_definitions(iPhoneMirror.IpcWriter.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.IpcWriter.Tests PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.IpcWriter.Tests PRIVATE iPhoneMirror.MusicRemote bcrypt ws2_32 winhttp iphlpapi)
    add_test(NAME IpcWriterTests COMMAND iPhoneMirror.IpcWriter.Tests)
    set_tests_properties(IpcWriterTests PROPERTIES TIMEOUT 15)

    add_executable(iPhoneMirror.DlnaPlaybackLifecycle.Tests tests/DlnaPlaybackLifecycleTests.cpp)
    target_compile_definitions(iPhoneMirror.DlnaPlaybackLifecycle.Tests PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.DlnaPlaybackLifecycle.Tests PRIVATE /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.DlnaPlaybackLifecycle.Tests PRIVATE ws2_32 winhttp)
    add_test(NAME DlnaPlaybackLifecycleTests COMMAND iPhoneMirror.DlnaPlaybackLifecycle.Tests)
    set_tests_properties(DlnaPlaybackLifecycleTests PROPERTIES TIMEOUT 15)

    add_executable(iPhoneMirror.DnsSdRegistrationPolicy.Tests
        tests/DnsSdRegistrationPolicyTests.cpp)
    target_include_directories(iPhoneMirror.DnsSdRegistrationPolicy.Tests PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR})
    target_compile_options(iPhoneMirror.DnsSdRegistrationPolicy.Tests PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    add_test(NAME DnsSdRegistrationPolicyTests
        COMMAND iPhoneMirror.DnsSdRegistrationPolicy.Tests)

    add_library(iPhoneMirror.WirelessHost.Stub SHARED
        tests/WirelessHostStub.cpp
        tests/WirelessHostStub.def)
    target_link_libraries(iPhoneMirror.WirelessHost.Stub PRIVATE ws2_32)
    set_target_properties(iPhoneMirror.WirelessHost.Stub PROPERTIES
        PREFIX ""
        OUTPUT_NAME "airplay2dll.stub")

    add_executable(iPhoneMirror.WirelessHost.Smoke tests/WirelessHostSmoke.cpp)
    target_include_directories(iPhoneMirror.WirelessHost.Smoke PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR})
    target_compile_definitions(iPhoneMirror.WirelessHost.Smoke PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.WirelessHost.Smoke PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.WirelessHost.Smoke PRIVATE ws2_32 winhttp)
    add_dependencies(iPhoneMirror.WirelessHost.Smoke
        iPhoneMirror.WirelessHost.Fixture iPhoneMirror.WirelessHost.Stub)
    add_test(NAME WirelessHostSmoke COMMAND iPhoneMirror.WirelessHost.Smoke
        $<TARGET_FILE:iPhoneMirror.WirelessHost.Fixture>
        $<TARGET_FILE:iPhoneMirror.WirelessHost.Stub>)
    set_tests_properties(WirelessHostSmoke PROPERTIES TIMEOUT 20)
    add_test(NAME WirelessHostRuntimePreflight COMMAND
        $<TARGET_FILE:iPhoneMirror.WirelessHost>
        --check-runtime --library $<TARGET_FILE:iPhoneMirror.WirelessHost.Stub>)
    set_tests_properties(WirelessHostRuntimePreflight PROPERTIES TIMEOUT 10)

    add_executable(iPhoneMirror.WirelessHost.PreflightSmoke
        tests/WirelessHostPreflightSmoke.cpp)
    target_compile_definitions(iPhoneMirror.WirelessHost.PreflightSmoke PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.WirelessHost.PreflightSmoke PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    add_dependencies(iPhoneMirror.WirelessHost.PreflightSmoke
        iPhoneMirror.WirelessHost iPhoneMirror.WirelessHost.Stub)
    add_test(NAME WirelessHostInvalidImagePreflight COMMAND
        iPhoneMirror.WirelessHost.PreflightSmoke
        $<TARGET_FILE:iPhoneMirror.WirelessHost>
        $<TARGET_FILE:iPhoneMirror.WirelessHost.Stub>)
    set_tests_properties(WirelessHostInvalidImagePreflight PROPERTIES TIMEOUT 10)

    add_executable(iPhoneMirror.WirelessReceiver.ProtocolSmoke
        tests/WirelessReceiverProtocolSmoke.cpp)
    target_include_directories(iPhoneMirror.WirelessReceiver.ProtocolSmoke PRIVATE
        ${CMAKE_CURRENT_SOURCE_DIR})
    target_compile_definitions(iPhoneMirror.WirelessReceiver.ProtocolSmoke PRIVATE
        UNICODE _UNICODE WIN32_LEAN_AND_MEAN NOMINMAX)
    target_compile_options(iPhoneMirror.WirelessReceiver.ProtocolSmoke PRIVATE
        /W4 /permissive- /utf-8 /EHsc)
    target_link_libraries(iPhoneMirror.WirelessReceiver.ProtocolSmoke PRIVATE
        iphlpapi ws2_32)
    add_dependencies(iPhoneMirror.WirelessReceiver.ProtocolSmoke
        iPhoneMirror.WirelessHost)
    add_test(NAME WirelessReceiverProtocolSmoke COMMAND
        iPhoneMirror.WirelessReceiver.ProtocolSmoke
        $<TARGET_FILE:iPhoneMirror.WirelessHost>)
    # This test sequentially starts a receiver for every unique catalog height.
    set_tests_properties(WirelessReceiverProtocolSmoke PROPERTIES TIMEOUT 90)
    add_test(NAME WirelessReceiverMusicSmoke COMMAND iPhoneMirror.WirelessReceiver.ProtocolSmoke
        $<TARGET_FILE:iPhoneMirror.WirelessHost> --music)
    set_tests_properties(WirelessReceiverMusicSmoke PROPERTIES TIMEOUT 30)
    add_test(NAME WirelessReceiverMediaRouteSmoke COMMAND
        iPhoneMirror.WirelessReceiver.ProtocolSmoke
        $<TARGET_FILE:iPhoneMirror.WirelessHost> --media-route)
    set_tests_properties(WirelessReceiverMediaRouteSmoke PROPERTIES
        SKIP_RETURN_CODE 77 TIMEOUT 35)
    set_tests_properties(WirelessReceiverProtocolSmoke WirelessReceiverMusicSmoke
        WirelessReceiverMediaRouteSmoke PROPERTIES
        RESOURCE_LOCK wireless_receiver_7100
        SKIP_REGULAR_EXPRESSION "Receiver smoke unavailable: TCP 7100 already in use")
endif()
