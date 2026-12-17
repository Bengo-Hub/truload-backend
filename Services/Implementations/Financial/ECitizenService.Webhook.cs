using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TruLoad.Backend.DTOs.Financial;
using TruLoad.Backend.Models.Financial;

namespace TruLoad.Backend.Services.Implementations.Financial;

/// <summary>
/// Payment notifications and bulk reconciliation. Both record a payment the same way, through
/// <see cref="RecordConfirmedPaymentAsync"/>.
/// </summary>
public partial class ECitizenService
{
    private const string PesaflowMethod = "pesaflow";

    public async Task<WebhookProcessingResult> ProcessWebhookNotificationAsync(
        Guid? invoiceId, PesaflowIpnPayload payload, CancellationToken ct = default)
    {
        var invoice = invoiceId == null
            ? null
            : await _context.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceId && i.DeletedAt == null, ct);

        // Keep every notification, with the body exactly as it arrived.
        var callback = new PaymentCallback
        {
            InvoiceId = invoice?.Id,
            CallbackType = "ipn_webhook",
            PesaflowInvoiceNumber = Truncate(payload.invoice_number, 100),
            PaymentReference = Truncate(payload.payment_reference, 100),
            Amount = payload.AmountPaid,
            Currency = Truncate(payload.currency, 3),
            PaymentDate = ParseUtc(payload.payment_date),
            RawPayload = payload.RawBody?.Replace("\0", string.Empty),
            Metadata = JsonSerializer.Serialize(new
            {
                payload.status,
                payload.payment_channel,
                payload.last_payment_amount,
                payload.invoice_amount
            })
        };
        _context.PaymentCallbacks.Add(callback);
        await _context.SaveChangesAsync(ct);

        if (invoice == null)
        {
            _logger.LogWarning("IPN: no invoice for ref {InvoiceRef} / bill {BillNo}",
                payload.client_invoice_ref, payload.invoice_number);
            return WebhookProcessingResult.InvoiceNotFound;
        }

        var credentials = await _integrationConfigService.GetDecryptedCredentialsAsync(ProviderName, ct);
        var signed = IsSignedByPesaflow(payload, credentials);
        callback.SignatureVerified = signed;
        await _context.SaveChangesAsync(ct);

        if (invoice.Status == "paid")
            return WebhookProcessingResult.AlreadyProcessed;

        if (invoice.Status is "void" or "cancelled")
        {
            _logger.LogError("IPN: payment notification for {Status} invoice {InvoiceNo}; needs manual review",
                invoice.Status, invoice.InvoiceNo);
            return WebhookProcessingResult.Error;
        }

        // The signature covers the bill number and the amount, not our invoice reference, so a
        // signed notification is only taken at its word for the bill this invoice already holds.
        var trusted = signed
            && !string.IsNullOrWhiteSpace(invoice.PesaflowInvoiceNumber)
            && string.Equals(invoice.PesaflowInvoiceNumber, payload.invoice_number, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(payload.currency)
                || string.Equals(payload.currency, invoice.Currency, StringComparison.OrdinalIgnoreCase))
            && payload.status?.Trim().ToUpperInvariant() is "PAID" or "SUCCESS" or "SETTLED"
            && payload.AmountPaid > 0;

        decimal paidOnBill;
        string? reference, channel;
        if (trusted)
        {
            (paidOnBill, reference, channel) = (payload.AmountPaid!.Value, payload.payment_reference, payload.payment_channel);
        }
        else
        {
            // Anything else is only a hint: ask eCitizen itself what was paid on this invoice's bill.
            var status = await ConfirmWithPesaflowAsync(invoice, payload.invoice_number, ct);
            if (status == null)
            {
                _logger.LogWarning("IPN: payment not confirmed for invoice {InvoiceNo} (signed={Signed}, status={Status})",
                    invoice.InvoiceNo, signed, payload.status);
                return signed ? WebhookProcessingResult.PaymentFailed : WebhookProcessingResult.InvalidSignature;
            }
            (paidOnBill, reference, channel) = (status.AmountPaid, status.PaymentReference, status.PaymentChannel);
        }

        var billNo = invoice.PesaflowInvoiceNumber ?? payload.invoice_number;
        return await RecordConfirmedPaymentAsync(invoice, billNo, paidOnBill, reference, channel, ct)
            ? WebhookProcessingResult.Success
            : WebhookProcessingResult.AlreadyProcessed;
    }

    public async Task<int> ReconcileUnpaidInvoicesAsync(CancellationToken ct = default)
    {
        var unpaidIds = await _context.Invoices
            .Where(i => i.Status == "pending" && i.DeletedAt == null && i.PesaflowInvoiceNumber != null)
            .Select(i => i.Id)
            .ToListAsync(ct);

        var reconciled = 0;
        foreach (var id in unpaidIds)
        {
            try
            {
                var invoice = await _context.Invoices.FirstAsync(i => i.Id == id, ct);
                var status = await QueryPaymentStatusForAnyReferenceAsync(invoice, null, ct);
                if (status is { AmountPaid: > 0 }
                    && await RecordConfirmedPaymentAsync(invoice, invoice.PesaflowInvoiceNumber,
                        status.AmountPaid, status.PaymentReference, status.PaymentChannel, ct))
                {
                    reconciled++;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to reconcile invoice {InvoiceId}", id);
            }
        }

        _logger.LogInformation("Reconciliation complete: {Count} invoices reconciled", reconciled);
        return reconciled;
    }

    /// <summary>
    /// Records what eCitizen confirmed as paid on a bill. <paramref name="paidOnBill"/> is the total
    /// paid so far, so receipts already recorded are taken off, and the rest is capped at the
    /// invoice balance (eCitizen adds its own service fee). False when there is nothing left to record.
    /// </summary>
    private async Task<bool> RecordConfirmedPaymentAsync(
        Invoice invoice, string? billNo, decimal paidOnBill, string? gatewayReference, string? channel, CancellationToken ct)
    {
        var invoiceId = invoice.Id;
        var receipts = await _context.Receipts.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.InvoiceId == invoiceId && r.DeletedAt == null)
            .Select(r => new { r.AmountPaid, r.PaymentMethod })
            .ToListAsync(ct);

        var amount = Math.Min(
            paidOnBill - receipts.Where(r => r.PaymentMethod == PesaflowMethod).Sum(r => r.AmountPaid),
            invoice.AmountDue - receipts.Sum(r => r.AmountPaid));
        if (amount <= 0)
            return false;

        gatewayReference = Truncate(gatewayReference, 90);
        var reference = FirstNonBlank(gatewayReference, billNo, invoice.InvoiceNo)!;

        // The same money may already stand on a receipt: typed in by hand, or credited to another
        // invoice through the "paid under another reference" option.
        if (await _context.Receipts.IgnoreQueryFilters().AnyAsync(r => r.DeletedAt == null
                && ((reference != billNo && r.TransactionReference == reference)
                    || r.AlternateReference == reference
                    || (billNo != null && r.AlternateReference == billNo)), ct))
        {
            _logger.LogInformation("Payment {Reference} for invoice {InvoiceNo} is already on a receipt",
                reference, invoice.InvoiceNo);
            return false;
        }

        var (key, sequence) = await NextReceiptKeyAsync(invoiceId, ct);

        // Transaction references are unique; a later instalment without its own reference reuses the bill number.
        if (await _context.Receipts.IgnoreQueryFilters().AnyAsync(r => r.TransactionReference == reference, ct))
            reference = $"{reference}-{sequence + 1}";

        try
        {
            await _receiptService.RecordPaymentAsync(invoiceId, new RecordPaymentRequest
            {
                AmountPaid = amount,
                Currency = invoice.Currency,
                PaymentMethod = PesaflowMethod,
                TransactionReference = reference,
                IdempotencyKey = key
            }, Guid.Empty, ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException)
        {
            // Another notification or a status check recorded it first. Anything else is a real failure.
            _context.ChangeTracker.Clear();
            if (!await _context.Receipts.IgnoreQueryFilters().AnyAsync(r => r.IdempotencyKey == key, ct))
                throw;
            return false;
        }

        var receipt = await _context.Receipts.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.IdempotencyKey == key, ct);
        if (receipt != null && !string.IsNullOrWhiteSpace(channel))
            receipt.PaymentChannel = Truncate(channel, 50);
        invoice.PesaflowInvoiceNumber ??= billNo;
        invoice.PesaflowPaymentReference = reference;
        invoice.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);

        _logger.LogInformation("Recorded {Amount} {Currency} for invoice {InvoiceNo} ({Reference}, {Channel})",
            amount, invoice.Currency, invoice.InvoiceNo, reference, channel);
        return true;
    }

    /// <summary>
    /// Idempotency key for the next receipt of an invoice. Two callers recording the same payment at
    /// the same moment compute the same key, and its unique index lets only one of them through.
    /// </summary>
    private async Task<(Guid Key, int Sequence)> NextReceiptKeyAsync(Guid invoiceId, CancellationToken ct)
    {
        var sequence = await _context.Receipts.IgnoreQueryFilters().CountAsync(r => r.InvoiceId == invoiceId, ct);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{PesaflowMethod}:{invoiceId:N}:{sequence}"));
        return (new Guid(hash.AsSpan(0, 16)), sequence);
    }

    /// <summary>What eCitizen says was paid on the invoice's own bill; null when it confirms nothing.</summary>
    private async Task<PesaflowPaymentStatusResponse?> ConfirmWithPesaflowAsync(
        Invoice invoice, string? notifiedBillNo, CancellationToken ct)
    {
        var ownBill = invoice.PesaflowInvoiceNumber;
        var billNo = FirstNonBlank(ownBill, notifiedBillNo);
        if (billNo == null)
            return null;

        var status = await QueryPaymentStatusAsync(billNo, ct);
        if (status is not { AmountPaid: > 0 })
            return null;

        // A bill number we only know from the notification must be shown to belong to this invoice.
        return !string.IsNullOrWhiteSpace(ownBill) || status.ClientInvoiceRef == invoice.InvoiceNo ? status : null;
    }

    /// <summary>
    /// token_hash signs invoice_number + amount + secret. The amount is tried as sent and in the
    /// plain and two-decimal forms, since 40050, 40050.0 and 40050.00 sign differently.
    /// </summary>
    private bool IsSignedByPesaflow(PesaflowIpnPayload payload, Dictionary<string, string> credentials)
    {
        var apiKey = credentials.GetValueOrDefault("ApiKey");
        var apiSecret = credentials.GetValueOrDefault("ApiSecret");
        if (string.IsNullOrWhiteSpace(payload.token_hash) || string.IsNullOrEmpty(apiKey)
            || string.IsNullOrEmpty(apiSecret) || payload.AmountPaid is not { } amount)
            return false;

        return new[]
            {
                payload.amount_paid!,
                amount.ToString("0.##", CultureInfo.InvariantCulture),
                amount.ToString("F2", CultureInfo.InvariantCulture)
            }
            .Distinct()
            .Any(a => VerifyWebhookToken(payload.token_hash, $"{payload.invoice_number}{a}{apiSecret}", apiKey));
    }

    private static DateTime? ParseUtc(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date : null;

    private static string? Truncate(string? value, int max) =>
        value?.Length > max ? value[..max] : value;
}
