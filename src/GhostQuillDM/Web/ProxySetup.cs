using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace GhostQuillDM.Web;

/// <summary>Trust X-Forwarded-* headers from configured reverse proxies (docs/spec.md §11).</summary>
public static class ProxySetup
{
    public static void Configure(ForwardedHeadersOptions options, string? trustedProxies)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        foreach (var entry in (trustedProxies ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries))
        {
            if (entry.Contains('/'))
            {
                if (!System.Net.IPNetwork.TryParse(entry, out var network))
                {
                    throw new InvalidOperationException($"GhostQuill:TrustedProxies contains an invalid network '{entry}'.");
                }
                options.KnownIPNetworks.Add(network);
            }
            else
            {
                if (!IPAddress.TryParse(entry, out var address))
                {
                    throw new InvalidOperationException($"GhostQuill:TrustedProxies contains an invalid IP address '{entry}'.");
                }
                options.KnownProxies.Add(address);
            }
        }
    }
}
