using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using TruLoad.Backend.Services.Implementations.Financial;

namespace TruLoad.Backend.Controllers.Financial;

/// <summary>
/// Handles Pesaflow IPN (Instant Payment Notification) webhooks and payment callbacks.
/// These endpoints are unauthenticated - Pesaflow calls them directly.
/// A notification that cannot be processed right now is handed to Hangfire, which retries it, so
/// eCitizen gets HTTP 200 as soon as the notification is safely held here.
/// </summary>
[ApiController]
public class ECitizenWebhookController : ControllerBase
{
    private const int MaxBodyBytes = 64 * 1024;

    private readonly PesaflowWebhookProcessor _processor;
    private readonly IBackgroundJobClient _jobs;
    private readonly ILogger<ECitizenWebhookController> _logger;

    public ECitizenWebhookController(
        PesaflowWebhookProcessor processor,
        IBackgroundJobClient jobs,
        ILogger<ECitizenWebhookController> logger)
    {
        _processor = processor;
        _jobs = jobs;
        _logger = logger;
    }

    /// <summary>
    /// Pesaflow IPN webhook endpoint. Receives payment notifications as JSON or as a form.
    /// </summary>
    [HttpPost("api/v1/payments/webhook/ecitizen-pesaflow")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> HandleWebhook(CancellationToken ct)
    {
        // Read by hand: model binding accepts one content type only and drops what it cannot parse.
        string body;
        if (Request.ContentType?.StartsWith("multipart/", StringComparison.OrdinalIgnoreCase) == true)
        {
            body = QueryString.Create(await Request.ReadFormAsync(ct)).ToString();
        }
        else
        {
            using var reader = new StreamReader(Request.Body);
            body = await reader.ReadToEndAsync(ct);
        }
        var payload = PesaflowIpnParser.Parse(body);

        _logger.LogInformation(
            "Received Pesaflow IPN ({ContentType}): invoice_ref={InvoiceRef} bill={BillNo} payment_ref={PaymentRef} amount={Amount}",
            Request.ContentType, payload.client_invoice_ref, payload.invoice_number, payload.payment_reference, payload.amount_paid);

        try
        {
            // Not tied to the request: a caller that hangs up must not stop a payment half way.
            var result = await _processor.ProcessAsync(payload, CancellationToken.None);
            return Ok(new { status = result.ToString(), message = "Webhook processed" });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing Pesaflow IPN for {InvoiceRef}; queued for retry", payload.client_invoice_ref);
            _jobs.Schedule<PesaflowWebhookProcessor>(
                p => p.ProcessAsync(payload, CancellationToken.None), TimeSpan.FromMinutes(1));
            return Ok(new { status = "Queued", message = "Webhook received" });
        }
    }

    /// <summary>
    /// Legacy/fallback payment callback endpoint — the primary flow never reaches this (Pesaflow is
    /// given an absolute frontend URL directly at checkout time, see CreatePesaflowInvoiceAsync).
    /// Kept in case a Pesaflow merchant-portal-level default callback is ever pointed here instead.
    /// Redirects to the frontend payment result page (absolute URL — a bare relative Redirect() here
    /// previously stayed on this API host and 404'd, since Pesaflow drives the browser's top-level
    /// window, not an in-app fetch).
    /// </summary>
    [HttpGet("api/v1/payments/callback/ecitizen-pesaflow")]
    [AllowAnonymous]
    public async Task<IActionResult> HandleCallback(
        [FromQuery] string? invoice_ref,
        [FromQuery] string? status,
        CancellationToken ct)
    {
        _logger.LogInformation("Pesaflow callback: invoice_ref={InvoiceRef} status={Status}",
            invoice_ref, status);

        return Redirect(await _processor.BuildResultRedirectAsync(invoice_ref, status, ct));
    }
}
