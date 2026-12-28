// LANCache Manager - Copyright (C) 2025-2026 Regix and contributors
// SPDX-License-Identifier: AGPL-3.0-only
// See LICENSE and NOTICE.md in the repository root.

using System.Net;
using System.Net.Sockets;
using Docker.DotNet.Models;
using LancacheManager.Core.Interfaces;
using LancacheManager.Core.Services.SteamPrefill;

namespace LancacheManager.Core.Services;

public abstract partial class PrefillDaemonServiceBase
{
    private void StartNetworkDiagnostics(
        DaemonSession session,
        bool isHostMode,
        string? lancacheIpInjected,
        string? lancacheIpSource)
    {
        CancellationToken sessionToken;
        try
        {
            sessionToken = session.CancellationTokenSource.Token;
        }
        // A disposed source means the session's teardown owns it.
        catch (ObjectDisposedException)
        {
            return;
        }

        if (sessionToken.IsCancellationRequested || !IsSessionLive(session))
        {
            return;
        }

        FireAndForgetAsync(async () =>
        {
            try
            {
                NetworkDiagnostics diagnostics = await TestContainerConnectivityAsync(
                    session.ContainerId,
                    session.ContainerName,
                    isHostMode,
                    lancacheIpInjected,
                    lancacheIpSource,
                    sessionToken);

                DaemonSessionDto updated;
                lock (session.PrefillLock)
                {
                    if (sessionToken.IsCancellationRequested || !IsSessionLive(session))
                    {
                        return;
                    }

                    session.NetworkDiagnostics = diagnostics;
                    updated = DaemonSessionDto.FromSession(session);
                }

                await NotifyHubAsync(session, EventSessionUpdated, updated);
            }
            catch (OperationCanceledException) when (sessionToken.IsCancellationRequested)
            {
            }
        }, nameof(TestContainerConnectivityAsync));
    }

    private async Task<NetworkDiagnostics> TestContainerConnectivityAsync(
        string containerId,
        string containerName,
        bool isHostMode,
        string? lancacheIpInjected,
        string? lancacheIpSource,
        CancellationToken cancellationToken = default)
    {
        var diagnostics = new NetworkDiagnostics
        {
            UseHostNetworking = isHostMode,
            LancacheIpInjected = lancacheIpInjected,
            LancacheIpSource = lancacheIpSource
        };

        if (!_containerGateway.IsAvailable)
        {
            // The flag is nullable so an unanswered Docker call can stay unset. A missing client keeps the failed check.
            diagnostics.InternetConnectivity = false;
            return diagnostics;
        }

        _logger.LogInformation("═══════════════════════════════════════════════════════════════════════");
        _logger.LogInformation("  PREFILL CONTAINER NETWORK DIAGNOSTICS - {ContainerName}", containerName);
        _logger.LogInformation("═══════════════════════════════════════════════════════════════════════");

        // Test 1: Internet connectivity
        var (internetSuccess, internetError, internetStop) = await TestInternetConnectivityAsync(containerId, cancellationToken);
        diagnostics.InternetConnectivity = internetSuccess;
        diagnostics.InternetConnectivityError = internetError;
        // Docker did not answer. A result already stored stays; later execs would only repeat that wait.
        if (internetStop)
        {
            return diagnostics;
        }

        var (ipv4Success, ipv4Error, ipv4Stop) = await TestConnectivityByFamilyAsync(containerId, AddressFamily.InterNetwork, cancellationToken);
        diagnostics.InternetConnectivityIpv4 = ipv4Success;
        diagnostics.InternetConnectivityIpv4Error = ipv4Error;
        if (ipv4Stop)
        {
            return diagnostics;
        }

        var (ipv6Success, ipv6Error, ipv6Stop) = await TestConnectivityByFamilyAsync(containerId, AddressFamily.InterNetworkV6, cancellationToken);
        diagnostics.InternetConnectivityIpv6 = ipv6Success;
        diagnostics.InternetConnectivityIpv6Error = ipv6Error;
        if (ipv6Stop)
        {
            return diagnostics;
        }

        // Test 2: DNS resolution for service-specific lancache domains
        var dnsFinished = true;
        foreach (var domain in DiagnosticsDnsDomains)
        {
            var (dnsResult, dnsStop) = await TestDnsAsync(containerId, domain, cancellationToken);
            if (dnsResult is not null)
            {
                diagnostics.DnsResults.Add(dnsResult);
            }

            if (dnsResult is null || dnsStop)
            {
                dnsFinished = false;
                break;
            }
        }

        diagnostics.DnsFinished = dnsFinished;

        _logger.LogInformation("═══════════════════════════════════════════════════════════════════════");
        _logger.LogInformation("  END NETWORK DIAGNOSTICS");
        _logger.LogInformation("═══════════════════════════════════════════════════════════════════════");

        return diagnostics;
    }

    /// <summary>
    /// Tests internet connectivity from inside a container by attempting to reach Steam API.
    /// </summary>
    /// <returns>
    /// Success is null when Docker did not answer and the test did not run.
    /// Success is false when the test ran and the container could not reach the internet.
    /// Error is set only for that failed test.
    /// Stop is true when Docker did not answer, including after an earlier command in this test already failed.
    /// </returns>
    private async Task<(bool? Success, string? Error, bool Stop)> TestInternetConnectivityAsync(string containerId, CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("───────────────────────────────────────────────────────────────────────");
            _logger.LogInformation("  Testing Internet Connectivity...");
            _logger.LogInformation("───────────────────────────────────────────────────────────────────────");

            // Use wget with timeout to test connectivity (most minimal images have wget or curl)
            // Try wget first (Alpine-based images), then curl as fallback
            var connectivityUrl = DiagnosticsConnectivityUrl;
            var testCommands = new[]
            {
                new[] { "wget", "-q", "-O", "-", "--timeout=10", connectivityUrl },
                new[] { "curl", "-s", "-m", "10", connectivityUrl }
            };

            string? lastError = null;
            var dockerUnanswered = false;

            foreach (var cmd in testCommands)
            {
                try
                {
                    var (exitCode, _) = await ExecuteContainerCommandAsync(containerId, cmd, cancellationToken);
                    if (exitCode == 0)
                    {
                        _logger.LogInformation("  ✓ Internet connectivity: OK (reached {Url})", connectivityUrl);
                        return (true, null, false);
                    }
                    lastError = $"Command {cmd[0]} failed with exit code {exitCode}";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (DockerTimeoutException)
                {
                    if (lastError is null)
                    {
                        // The command never ran, so a connectivity failure would be the wrong record.
                        _logger.LogInformation("  • Internet connectivity: Not tested (Docker did not answer)");
                        return (null, null, true);
                    }

                    // An earlier command already failed. Keep that result and do not start another exec.
                    dockerUnanswered = true;
                    break;
                }
                catch (TimeoutException)
                {
                    lastError = "Connectivity check timed out";
                }
                catch (Exception ex)
                {
                    lastError = $"{cmd[0]}: {ex.Message}";
                }
            }

            _logger.LogWarning("  ✗ Internet connectivity: FAILED");
            _logger.LogWarning("    The prefill container cannot reach the internet.");
            _logger.LogWarning("    Login and prefill will not work.");
            _logger.LogWarning("    Error: {Error}", lastError);
            _logger.LogWarning("    ");
            _logger.LogWarning("    Possible fixes:");
            _logger.LogWarning("    - Try setting Prefill__NetworkMode=bridge in your docker-compose.yml");
            _logger.LogWarning("    - Ensure your Docker network has internet access");
            _logger.LogWarning("    - Check firewall rules for outbound connections");

            return (false, lastError, dockerUnanswered);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "  Could not test internet connectivity in container");
            return (false, ex.Message, false);
        }
    }

    /// <summary>
    /// Tests internet connectivity for a specific IP family (IPv4 or IPv6) from inside a container.
    /// Returns null when the container lacks tools that support the requested family flag.
    /// </summary>
    private async Task<(bool? Success, string? Error, bool Stop)> TestConnectivityByFamilyAsync(
        string containerId,
        AddressFamily family,
        CancellationToken cancellationToken)
    {
        var flag = family == AddressFamily.InterNetwork ? "-4" : "-6";
        var familyName = family == AddressFamily.InterNetwork ? "IPv4" : "IPv6";

        var connectivityUrl = DiagnosticsConnectivityUrl;
        var testCommands = new[]
        {
            new[] { "wget", "-q", "-O", "-", "--timeout=10", flag, connectivityUrl },
            new[] { "curl", "-s", "-m", "10", flag, connectivityUrl }
        };

        string? lastError = null;
        var supportedCommandAttempted = false;
        var dockerUnanswered = false;

        foreach (var cmd in testCommands)
        {
            try
            {
                var (exitCode, output) = await ExecuteContainerCommandAsync(containerId, cmd, cancellationToken);
                if (exitCode == 0)
                {
                    _logger.LogInformation("  ✓ {Family} connectivity: OK (reached {Url})", familyName, connectivityUrl);
                    return (true, null, false);
                }

                if (IsUnsupportedToolOutput(output))
                {
                    lastError = $"{cmd[0]} does not support {flag}";
                    continue;
                }

                supportedCommandAttempted = true;
                lastError = $"Command {cmd[0]} {flag} failed with exit code {exitCode}";
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (DockerTimeoutException)
            {
                if (lastError is null)
                {
                    // The command never ran, so a family failure would be the wrong record.
                    _logger.LogInformation("  • {Family} connectivity: Not tested (Docker did not answer)", familyName);
                    return (null, null, true);
                }

                // An earlier command already failed. Keep that result and do not start another exec.
                dockerUnanswered = true;
                break;
            }
            catch (TimeoutException)
            {
                supportedCommandAttempted = true;
                lastError = $"{familyName} connectivity check timed out";
            }
            catch (Exception ex)
            {
                if (IsUnsupportedToolOutput(ex.Message))
                {
                    lastError = $"{cmd[0]} does not support {flag}";
                    continue;
                }

                supportedCommandAttempted = true;
                lastError = $"{cmd[0]}: {ex.Message}";
            }
        }

        if (!supportedCommandAttempted)
        {
            _logger.LogInformation("  • {Family} connectivity: Not tested (tooling not available)", familyName);
            return (null, lastError, dockerUnanswered);
        }

        _logger.LogWarning("  ✗ {Family} connectivity: FAILED ({Error})", familyName, lastError);
        return (false, lastError, dockerUnanswered);
    }

    /// <summary>
    /// Tests DNS resolution for a specific domain from inside a container.
    /// For lancache domains, this should resolve to your cache server IP.
    /// </summary>
    private async Task<(DnsTestResult? Result, bool Stop)> TestDnsAsync(string containerId, string domain, CancellationToken cancellationToken)
    {
        var result = new DnsTestResult { Domain = domain };

        try
        {
            _logger.LogInformation("───────────────────────────────────────────────────────────────────────");
            _logger.LogInformation("  Testing DNS Resolution for {Domain}...", domain);
            _logger.LogInformation("───────────────────────────────────────────────────────────────────────");

            // Try multiple methods to resolve DNS (nslookup, getent, or ping)
            var dnsCommands = new[]
            {
                new[] { "nslookup", domain },
                new[] { "getent", "hosts", domain },
                new[] { "ping", "-c", "1", "-W", "2", domain }
            };

            List<string>? resolvedIps = null;
            string? lastError = null;
            var dockerUnanswered = false;

            foreach (var cmd in dnsCommands)
            {
                try
                {
                    var (exitCode, output) = await ExecuteContainerCommandAsync(containerId, cmd, cancellationToken);
                    if (exitCode == 0 && !string.IsNullOrWhiteSpace(output))
                    {
                        // Extract IPs from output
                        resolvedIps = ExtractIpsFromOutput(output, cmd[0]);
                        if (resolvedIps.Count > 0)
                        {
                            break;
                        }
                    }
                    lastError = $"Command {cmd[0]} returned no IP";
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (DockerTimeoutException)
                {
                    if (lastError is null && (resolvedIps is null || resolvedIps.Count == 0))
                    {
                        // The command never ran, so a failed lookup would be the wrong record.
                        _logger.LogInformation("  • DNS resolution for {Domain}: Not tested (Docker did not answer)", domain);
                        return (null, true);
                    }

                    // An earlier command already produced a result. Keep it and do not start another exec.
                    dockerUnanswered = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = $"{cmd[0]}: {ex.Message}";
                }
            }

            if (resolvedIps != null && resolvedIps.Count > 0)
            {
                result.Success = true;
                result.ResolvedIps = resolvedIps;
                result.IsPrivateIp = resolvedIps.Any(StatusCheck.LancacheServerLocator.IsPrivateIp);

                _logger.LogInformation("  {Domain} resolved to {IpAddresses}", domain, string.Join(", ", resolvedIps));

                // Check if it's a lancache IP (typically private IPs like 192.168.x.x, 10.x.x.x, etc.)
                if (result.IsPrivateIp)
                {
                    _logger.LogInformation("  ✓ DNS looks correct (private IP - likely your lancache server)");
                }
                else
                {
                    _logger.LogInformation("  ⚠ DNS resolved to a public IP ({IpAddress})", string.Join(", ", resolvedIps));
                }
            }
            else
            {
                result.Success = false;
                result.Error = lastError ?? "Could not resolve domain";

                _logger.LogWarning("  ✗ Could not resolve {Domain}", domain);
                _logger.LogWarning("    Error: {Error}", lastError);
                _logger.LogWarning("    ");
                _logger.LogWarning("    If this is expected (no lancache-dns), you can ignore this warning.");
                _logger.LogWarning("    Otherwise, check your DNS configuration.");
            }

            return (result, dockerUnanswered);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            _logger.LogWarning(ex, "  Could not test DNS resolution for {Domain}", domain);
            return (result, false);
        }
    }

    /// <summary>
    /// Executes a command inside a container and returns the exit code and output.
    /// </summary>
    private async Task<(long exitCode, string output)> ExecuteContainerCommandAsync(
        string containerId,
        string[] command,
        CancellationToken cancellationToken)
    {
        if (!_containerGateway.IsAvailable)
        {
            throw new InvalidOperationException("Docker client not available");
        }

        // Create exec instance
        var execCreateResponse = await _containerGateway.ExecCreateContainerAsync(
            containerId,
            new ContainerExecCreateParameters
            {
                Cmd = command,
                AttachStdout = true,
                AttachStderr = true
            },
            cancellationToken);

        // Start exec and capture output
        using var stream = await _containerGateway.StartAndAttachContainerExecAsync(
            execCreateResponse.ID,
            false,
            cancellationToken);

        // Read output (with timeout)
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));

        using var memoryStream = new MemoryStream();
        try
        {
            await stream.CopyOutputToAsync(null, memoryStream, null, cts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && cts.IsCancellationRequested)
        {
            throw new TimeoutException("Container command timed out after 15 seconds");
        }
        memoryStream.Position = 0;
        using var reader = new StreamReader(memoryStream);
        var output = await reader.ReadToEndAsync(cts.Token);

        // Get exit code
        var execInspect = await _containerGateway.InspectContainerExecAsync(execCreateResponse.ID, cancellationToken);

        return (execInspect.ExitCode, output);
    }

    /// <summary>
    /// Extracts an IP address from command output based on the command type.
    /// </summary>
    private static List<string> ExtractIpsFromOutput(string output, string command)
    {
        var ipv4Pattern = @"\b(?:\d{1,3}\.){3}\d{1,3}\b";
        var ipv6Pattern = @"\b(?:[0-9a-fA-F]{0,4}:){2,7}[0-9a-fA-F]{0,4}\b";
        var ips = new List<string>();

        if (command == "nslookup")
        {
            // nslookup output format:
            // Server:  dns-server
            // Address:  8.8.8.8       <-- DNS server, skip this
            //
            // Name:    domain.com
            // Address: 172.16.2.98   <-- Resolved IP, we want this
            //
            // Look for IP after "Name:" line
            var lines = output.Split('\n');
            bool foundNameLine = false;

            foreach (var line in lines)
            {
                if (line.Contains("Name:"))
                {
                    foundNameLine = true;
                    continue;
                }

                if (foundNameLine && line.Contains("Address"))
                {
                    ips.AddRange(ExtractIpsFromLine(line, ipv4Pattern, ipv6Pattern));
                }
            }

            return FilterIps(ips);
        }

        // For getent and ping, just find the first non-loopback IP
        ips.AddRange(ExtractIpsFromText(output, ipv4Pattern, ipv6Pattern));
        return FilterIps(ips);
    }

    private static List<string> ExtractIpsFromLine(string line, string ipv4Pattern, string ipv6Pattern)
    {
        var ips = new List<string>();
        ips.AddRange(ExtractMatches(line, ipv4Pattern));
        ips.AddRange(ExtractMatches(line, ipv6Pattern));
        return ips;
    }

    private static List<string> ExtractIpsFromText(string text, string ipv4Pattern, string ipv6Pattern)
    {
        var ips = new List<string>();
        ips.AddRange(ExtractMatches(text, ipv4Pattern));
        ips.AddRange(ExtractMatches(text, ipv6Pattern));
        return ips;
    }

    private static List<string> ExtractMatches(string text, string pattern)
    {
        var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern);
        var results = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in matches)
        {
            results.Add(match.Value);
        }

        return results;
    }

    private static List<string> FilterIps(List<string> ips)
    {
        var filtered = new List<string>();
        foreach (var ip in ips)
        {
            if (!IPAddress.TryParse(ip, out var address)) continue;
            if (IPAddress.IsLoopback(address)) continue;
            if (filtered.Contains(ip)) continue;
            filtered.Add(ip);
        }

        return filtered;
    }

    private static bool IsUnsupportedToolOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return false;
        var lower = output.ToLowerInvariant();
        return lower.Contains("not found") ||
               lower.Contains("unknown option") ||
               lower.Contains("unrecognized option") ||
               lower.Contains("invalid option");
    }
}
