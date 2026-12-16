# SPDX-License-Identifier: GPL-3.0-only
[CmdletBinding()]
param([Parameter(Mandatory)][string]$SourceRoot)
$ErrorActionPreference = 'Stop'

# Apply after the receiver's music patch. Keep the original two entry points
# ABI-compatible; the diagnostic export is optional for older host binaries.
function Replace-Once([string]$Before, [string]$After) {
    $Before = $Before.Replace("`r`n", "`n")
    $After = $After.Replace("`r`n", "`n")
    $index = $script:text.IndexOf($Before, [StringComparison]::Ordinal)
    if ($index -lt 0 -or $index -ne $script:text.LastIndexOf($Before, [StringComparison]::Ordinal)) {
        throw "Unexpected AirPlay startup patch context in $script:relative : $Before"
    }
    $script:text = $script:text.Replace($Before, $After)
}

$files = [ordered]@{}
$marker = 'IPHONE_MIRROR_CHECKED_STARTUP'
foreach ($relative in @('AirPlayServerLib/lib/httpd.c', 'AirPlayServerLib/lib/netutils.c',
        'airplay2dll/src/FgAirplayServer.cpp', 'airplay2dll/src/Airplay2Export.cpp')) {
    $path = Join-Path $SourceRoot $relative
    $text = [IO.File]::ReadAllText($path).Replace("`r`n", "`n")
    if ($text.Contains($marker)) { continue }

    switch ($relative) {
        'AirPlayServerLib/lib/httpd.c' {
            Replace-Once 'struct http_connection_s {' @'
/* IPHONE_MIRROR_CHECKED_STARTUP: preserve the exact failure across stop(),
 * socket cleanup and destruction of the opaque server object. The host reads
 * this on the calling thread, before starting any other receiver. */
static __declspec(thread) int im_start_stage, im_start_wsa;
static __declspec(thread) unsigned im_start_port;
static __declspec(thread) unsigned long im_start_win32;

void im_record_start_failure(int stage, unsigned port, int wsa, unsigned long win32)
{
    im_start_stage = stage;
    im_start_port = port;
    im_start_wsa = wsa;
    im_start_win32 = win32;
}

int im_get_start_failure(unsigned *port, int *wsa, unsigned long *win32)
{
    if (port) *port = im_start_port;
    if (wsa) *wsa = im_start_wsa;
    if (win32) *win32 = im_start_win32;
    return im_start_stage;
}

struct http_connection_s {
'@
            # The pinned httpd uses run_mutex throughout startup and shutdown
            # but only zero-initializes it. Do not race teardown with a worker.
            Replace-Once '/* Initial status joined */' @'
MUTEX_CREATE(httpd->run_mutex);
    if (!httpd->run_mutex) {
        free(httpd->connections);
        free(httpd);
        return NULL;
    }

    /* Initial status joined */
'@
            Replace-Once "httpd_stop(httpd);`n`n`t`tfree(httpd->connections);" @'
httpd_stop(httpd);
        MUTEX_DESTROY(httpd->run_mutex);
        free(httpd->connections);
'@
            Replace-Once '/* Close server sockets since they are not used any more */' @'
/* Synchronize the worker's final close with httpd_stop. */
    MUTEX_LOCK(httpd->run_mutex);
'@
            Replace-Once 'logger_log(httpd->logger, LOGGER_INFO, "Exiting HTTP thread: %d", httpd->thread);' @'
MUTEX_UNLOCK(httpd->run_mutex);
    logger_log(httpd->logger, LOGGER_INFO, "Exiting HTTP thread: %d", httpd->thread);
'@
            Replace-Once 'logger_log(httpd->logger, LOGGER_ERR, "Error initialising socket %d", SOCKET_GET_ERROR());' @'
im_record_start_failure(1, *port, SOCKET_GET_ERROR(), 0);
        logger_log(httpd->logger, LOGGER_ERR, "Error initialising socket %d", im_start_wsa);
'@
            foreach ($family in @('IPv4', 'IPv6')) {
                $line = 'logger_log(httpd->logger, LOGGER_ERR, "Error listening to ' + $family + ' socket");'
                Replace-Once $line ("im_record_start_failure(2, *port, SOCKET_GET_ERROR(), 0);`n        " + $line)
            }
            Replace-Once 'THREAD_CREATE(httpd->thread, httpd_thread, httpd);' @'
THREAD_CREATE(httpd->thread, httpd_thread, httpd);
    if (!httpd->thread) {
        im_record_start_failure(3, *port, 0, GetLastError());
        httpd->running = 0;
        httpd->joined = 1;
        if (httpd->server_fd4 != -1) closesocket(httpd->server_fd4);
        if (httpd->server_fd6 != -1) closesocket(httpd->server_fd6);
        httpd->server_fd4 = httpd->server_fd6 = -1;
        MUTEX_UNLOCK(httpd->run_mutex);
        return -3;
    }
'@
        }
        'AirPlayServerLib/lib/netutils.c' {
            # Disallow taking over the other application's RAOP or AirPlay
            # port between preflight and bind. The legacy dual-host listener
            # and all sockets allocated at SETUP retain their original policy.
            Replace-Once 'ret = setsockopt(server_fd, SOL_SOCKET, SO_REUSEADDR, &reuseaddr, sizeof (reuseaddr));' @'
/* IPHONE_MIRROR_CHECKED_STARTUP */
    ret = setsockopt(server_fd, SOL_SOCKET,
        (!use_udp && !local && *port && *port != 7100) ? SO_EXCLUSIVEADDRUSE : SO_REUSEADDR,
        (const char *)&reuseaddr, sizeof(reuseaddr));
'@
        }
        'airplay2dll/src/FgAirplayServer.cpp' {
            Replace-Once 'BOOL GetMacAddress(char strMac[6]);' @'
BOOL GetMacAddress(char strMac[6]);
/* IPHONE_MIRROR_CHECKED_STARTUP */
extern "C" void im_record_start_failure(int stage, unsigned port, int wsa, unsigned long win32);
'@
            Replace-Once 'm_pCallback = callback;' @'
m_pCallback = callback;
    im_record_start_failure(0, 0, 0, 0);
'@
            foreach ($call in @('airplay_start(m_pAirplay, &airplay_port, hwaddr, sizeof(hwaddr), NULL)',
                   'raop_start(m_pRaop, &raop_port)')) {
                Replace-Once ("ret = $call;`n`t`tif (ret < 0) {") ("ret = $call;`n`t`tif (ret != 1) {`n`t`t`tif (!ret) ret = -1;")
            }
            foreach ($call in @('dnssd_register_raop(m_pDnsSd, serverName, raop_port, hwaddr, sizeof(hwaddr), 0)',
                   'dnssd_register_airplay(m_pDnsSd, serverName, airplay_port, hwaddr, sizeof(hwaddr))')) {
                $line = "ret = $call;`n`t`tif (ret < 0) {"
                Replace-Once $line ($line + "`n`t`t`tim_record_start_failure(4, 0, 0, 0);")
            }
            Replace-Once "if (ret != 0) {`n`t`tstop();`n`t}`n`n`treturn 0;" @'
if (ret != 0) {
        stop();
    }
    return ret;
'@
        }
        'airplay2dll/src/Airplay2Export.cpp' {
            Replace-Once 'pServer->start(serverName, raopPort, airplayPort, callback);' @'
if (pServer->start(serverName, raopPort, airplayPort, callback) != 0) {
        delete pServer;
        return nullptr;
    }
'@
            Replace-Once 'server->start(name, raopPort, airplayPort, callback);' @'
if (server->start(name, raopPort, airplayPort, callback) != 0) {
        delete server;
        return nullptr;
    }
'@
            $text += @'

/* IPHONE_MIRROR_CHECKED_STARTUP */
extern "C" int im_get_start_failure(unsigned *port, int *wsa, unsigned long *win32);
extern "C" __declspec(dllexport) int fgServerGetStartError(unsigned *port, int *wsa, unsigned long *win32)
{
    return im_get_start_failure(port, wsa, win32);
}
'@
        }
    }
    if (!$text.Contains($marker)) { throw "Startup patch was not applied to $relative" }
    $files[$path] = $text
}

if ($files.Count -eq 0) { return }
if ($files.Count -ne 4) { throw 'AirPlay startup patch is only partially applied.' }
foreach ($file in $files.GetEnumerator()) {
    $encoding = [Text.UTF8Encoding]::new($file.Key.EndsWith('.cpp'), $true)
    [IO.File]::WriteAllText($file.Key, $file.Value.Replace("`r`n", "`n"), $encoding)
}
Write-Host 'Applied AirPlay startup return, listener ownership and Winsock diagnostics patch.'
