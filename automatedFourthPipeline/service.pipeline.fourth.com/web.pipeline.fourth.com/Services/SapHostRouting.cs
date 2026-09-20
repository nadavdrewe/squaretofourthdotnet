using System;
using Microsoft.AspNetCore.Http;

namespace web.pipeline.fourth.com.Services;

public static class SapHostRouting
{
    public static bool IsSapHost(HostString host) =>
        host.Host.Equals("squaresap.store", StringComparison.OrdinalIgnoreCase) ||
        host.Host.Equals("www.squaresap.store", StringComparison.OrdinalIgnoreCase);

    public static bool IsAllowedPath(PathString path) =>
        path == "/" ||
        path.StartsWithSegments("/sap") ||
        path.StartsWithSegments("/Access") ||
        path.StartsWithSegments("/health") ||
        path.StartsWithSegments("/Home/Error") ||
        path.StartsWithSegments("/css") ||
        path.StartsWithSegments("/js") ||
        path.StartsWithSegments("/images") ||
        path.StartsWithSegments("/lib") ||
        path == "/favicon.ico" ||
        path == "/robots.txt";
}
