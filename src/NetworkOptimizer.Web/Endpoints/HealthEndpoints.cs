using ApexCharts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using NetworkOptimizer.Audit;
using NetworkOptimizer.Audit.Analyzers;
using NetworkOptimizer.Audit.Services;
using NetworkOptimizer.Core.Helpers;
using NetworkOptimizer.Monitoring.Providers;
using NetworkOptimizer.Storage.Models;
using NetworkOptimizer.UniFi;
using NetworkOptimizer.Web;
using NetworkOptimizer.Web.Endpoints;
using NetworkOptimizer.Web.Services;
using NetworkOptimizer.Web.Services.Authorization;
using NetworkOptimizer.Web.Services.Gates;
using NetworkOptimizer.Web.Services.Identity;
using NetworkOptimizer.Web.Services.CableModemProviders;
using NetworkOptimizer.Web.Services.Licensing;
using NetworkOptimizer.Web.Services.OntProviders;
using NetworkOptimizer.Web.Services.Ssh;
using NetworkOptimizer.WiFi.Models;
using Serilog;
using Serilog.Events;

namespace NetworkOptimizer.Web.Endpoints;

/// <summary>
/// Liveness probe. Anonymous by design: container and reverse-proxy health checks run before any session exists.
/// </summary>
public static class HealthEndpoints
{
    /// <summary>
    /// Differs in every run of the server. A page that lost its connection compares it with the run its circuit
    /// lived in: after a restart that circuit is gone for good, so it reloads at once instead of trying to rejoin.
    /// </summary>
    public static string BootId { get; } = Guid.NewGuid().ToString("N");

    public static void Map(WebApplication app)
    {
        // Anonymous by design: container and reverse-proxy health checks run before any session
        // exists, and the response carries no information about the install.
        app.MapGet("/api/health", () => Results.Ok(new { status = "healthy", timestamp = DateTime.UtcNow, boot = BootId }))
            .AllowAnonymous();
    }
}
