using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using TruLoad.Backend.DTOs.Financial;

namespace TruLoad.Backend.Services.Implementations.Financial;

/// <summary>
/// Reads a payment notification sent as JSON or as a form. The content type is not trusted, and
/// values stay as sent because the signature is computed over the amount as text.
/// </summary>
public static class PesaflowIpnParser
{
    public static PesaflowIpnPayload Parse(string body)
    {
        var fields = ReadFields(body);
        string? Get(string name) => fields.GetValueOrDefault(name)?.Trim() is { Length: > 0 } value ? value : null;

        return new PesaflowIpnPayload
        {
            payment_channel = Get("payment_channel"),
            client_invoice_ref = Get("client_invoice_ref"),
            payment_reference = Get("payment_reference"),
            currency = Get("currency"),
            amount_paid = Get("amount_paid"),
            invoice_amount = Get("invoice_amount"),
            status = Get("status"),
            invoice_number = Get("invoice_number"),
            payment_date = Get("payment_date"),
            token_hash = Get("token_hash"),
            last_payment_amount = Get("last_payment_amount"),
            RawBody = body
        };
    }

    private static Dictionary<string, string?> ReadFields(string body)
    {
        var fields = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (body.TrimStart().StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(body);
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    fields[p.Name] = p.Value.ValueKind switch
                    {
                        JsonValueKind.String => p.Value.GetString(),
                        JsonValueKind.Null => null,
                        JsonValueKind.Array when p.Value.GetArrayLength() > 0 && p.Value[0].ValueKind == JsonValueKind.String
                            => p.Value[0].GetString(),
                        _ => p.Value.GetRawText()
                    };
                }
                return fields;
            }
            catch (JsonException)
            {
                // Not JSON after all; read it as a form.
            }
        }

        foreach (var (name, values) in QueryHelpers.ParseQuery(body))
            fields[name] = values.FirstOrDefault();
        return fields;
    }
}
