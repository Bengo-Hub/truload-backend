using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.Financial;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Services.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Financial;

namespace TruLoad.Backend.Services.Implementations.Financial;

/// <summary>
/// Routes a Pesaflow call to the tenant that owns the invoice. eCitizen sends no tenant header, so
/// the request itself always looks like the default tenant, while a tenant such as KURA keeps its
/// invoices (and its eCitizen credentials) in its own database.
/// Every matching invoice is handled in a scope bound to its own database and organisation.
/// </summary>
public class PesaflowWebhookProcessor
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TenantConnectionStringProvider _connections;
    private readonly ILogger<PesaflowWebhookProcessor> _logger;

    public PesaflowWebhookProcessor(
        IServiceScopeFactory scopeFactory,
        TenantConnectionStringProvider connections,
        ILogger<PesaflowWebhookProcessor> logger)
    {
        _scopeFactory = scopeFactory;
        _connections = connections;
        _logger = logger;
    }

    private sealed record Match(string? DatabaseSlug, Guid InvoiceId, Guid OrganizationId, string OrganizationCode);

    /// <summary>Also run by Hangfire, which retries it when it throws. Safe to repeat.</summary>
    public async Task<WebhookProcessingResult> ProcessAsync(PesaflowIpnPayload payload, CancellationToken ct = default)
    {
        var matches = await FindInvoicesAsync(payload.invoice_number, payload.client_invoice_ref, ct);
        if (matches.Count == 0)
        {
            // Stored without an invoice, so that the notification is not lost.
            await using var scope = CreateScope(null, Guid.Empty, string.Empty);
            return await scope.ServiceProvider.GetRequiredService<IECitizenService>()
                .ProcessWebhookNotificationAsync(null, payload, ct);
        }

        // Invoice numbers can repeat between databases. Each candidate is checked with its own
        // tenant's credentials, so only the real owner of the payment gets past confirmation.
        var result = WebhookProcessingResult.InvoiceNotFound;
        foreach (var match in matches)
        {
            await using var scope = CreateScope(match.DatabaseSlug, match.OrganizationId, match.OrganizationCode);
            result = await scope.ServiceProvider.GetRequiredService<IECitizenService>()
                .ProcessWebhookNotificationAsync(match.InvoiceId, payload, ct);

            _logger.LogInformation("IPN for bill {BillNo} / ref {InvoiceRef}: {Result} on {Database}",
                payload.invoice_number, payload.client_invoice_ref, result, match.DatabaseSlug ?? "default");

            if (result is WebhookProcessingResult.Success or WebhookProcessingResult.AlreadyProcessed)
                return result;
        }
        return result;
    }

    /// <summary>The result page for the fallback browser callback, in the tenant that owns the invoice.</summary>
    public async Task<string> BuildResultRedirectAsync(string? invoiceRef, string? status, CancellationToken ct = default)
    {
        var match = (await FindInvoicesAsync(null, invoiceRef, ct)).FirstOrDefault();
        await using var scope = CreateScope(match?.DatabaseSlug, match?.OrganizationId ?? Guid.Empty, match?.OrganizationCode ?? string.Empty);
        return await scope.ServiceProvider.GetRequiredService<IECitizenService>()
            .BuildFallbackResultRedirectAsync(invoiceRef, status, ct);
    }

    private async Task<List<Match>> FindInvoicesAsync(string? billNo, string? invoiceRef, CancellationToken ct)
    {
        billNo = string.IsNullOrWhiteSpace(billNo) ? null : billNo.Trim();
        invoiceRef = string.IsNullOrWhiteSpace(invoiceRef) ? null : invoiceRef.Trim();
        var matches = new List<Match>();
        if (billNo == null && invoiceRef == null)
            return matches;

        var databases = _connections.GetDedicatedTenantDatabases().Select(d => (string?)d.Slug).Append(null);
        foreach (var slug in databases)
        {
            await using var scope = CreateScope(slug, Guid.Empty, slug ?? string.Empty);
            var db = scope.ServiceProvider.GetRequiredService<TruLoadDbContext>();

            // Our reference alone is enough only where it cannot contradict the bill number.
            var found = await db.Invoices.IgnoreQueryFilters().AsNoTracking()
                .Where(i => i.DeletedAt == null
                    && ((billNo != null && i.PesaflowInvoiceNumber == billNo)
                        || (invoiceRef != null && i.InvoiceNo == invoiceRef
                            && (billNo == null || i.PesaflowInvoiceNumber == null))))
                .OrderBy(i => i.PesaflowInvoiceNumber == null).ThenBy(i => i.Id)
                .Select(i => new
                {
                    i.Id,
                    i.OrganizationId,
                    Code = db.Organizations.IgnoreQueryFilters().Where(o => o.Id == i.OrganizationId).Select(o => o.Code).FirstOrDefault()
                })
                .Take(5)
                .ToListAsync(ct);

            matches.AddRange(found.Select(i => new Match(slug, i.Id, i.OrganizationId, i.Code ?? slug ?? string.Empty)));
        }
        return matches;
    }

    private AsyncServiceScope CreateScope(string? databaseSlug, Guid organizationId, string organizationCode)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        var tenant = scope.ServiceProvider.GetRequiredService<TenantContext>();
        tenant.OrganizationId = organizationId;
        tenant.OrganizationCode = databaseSlug ?? organizationCode;
        // The shared database also holds a test copy of tenants that have their own database;
        // test mode keeps their code from routing this scope to the live one.
        tenant.IsTestMode = databaseSlug == null;
        tenant.CanAccessAllStations = true;
        return scope;
    }
}
