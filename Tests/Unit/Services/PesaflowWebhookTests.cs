using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using System.Net;
using TruLoad.Backend.Data;
using TruLoad.Backend.DTOs.Financial;
using TruLoad.Backend.Middleware;
using TruLoad.Backend.Models;
using TruLoad.Backend.Models.Financial;
using TruLoad.Backend.Services.Implementations.Financial;
using TruLoad.Backend.Services.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Financial;
using TruLoad.Backend.Services.Interfaces.Infrastructure;
using TruLoad.Backend.Services.Interfaces.Shared;
using TruLoad.Backend.Services.Interfaces.System;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Services;

/// <summary>
/// eCitizen payment notifications from the raw body to the receipt, with the shared database and
/// one tenant (kura) on its own database, as in production.
/// </summary>
public class PesaflowWebhookTests
{
    private const string Bill = "YGZNKJXPN";
    private const string InvoiceNo = "KURAINV-2026-000101";

    /// <summary>eCitizen's payment status endpoint: what it says was paid on each bill.</summary>
    private sealed class FakePesaflow : HttpMessageHandler
    {
        public Dictionary<string, string> Status { get; } = new();
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.Contains("oauth"))
                return Respond("{\"token\":\"t\",\"expiry\":3599}");
            var bill = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["ref_no"]!;
            Asked.Add(bill);
            return Respond(Status.GetValueOrDefault(bill, "{\"status\":\"pending\",\"amount_paid\":\"0\"}"));
        }

        private static Task<HttpResponseMessage> Respond(string body) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private sealed class World
    {
        private readonly string _id = Guid.NewGuid().ToString();
        private readonly ServiceProvider _services;
        private int _receiptNo;
        public FakePesaflow Pesaflow { get; } = new();

        public World()
        {
            var config = new Mock<IIntegrationConfigService>();
            config.Setup(c => c.GetDecryptedCredentialsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Dictionary<string, string> { ["ApiKey"] = "k", ["ApiSecret"] = "s", ["ApiClientId"] = "1" });
            config.Setup(c => c.GetByProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IntegrationConfigDto { BaseUrl = "https://pesaflow.example", AppBaseUrl = "https://app.example" });

            var numbers = new Mock<IDocumentNumberService>();
            numbers.Setup(n => n.GenerateNumberAsync(It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                .ReturnsAsync(() => $"RCT-{++_receiptNo}");

            var connections = new TenantConnectionStringProvider(
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["TenantDatabases:kura"] = "kuraweigh" }).Build(),
                "shared");

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton(connections);
            services.AddScoped<TenantContext>();
            services.AddScoped<ITenantContext>(sp => sp.GetRequiredService<TenantContext>());
            services.AddScoped(sp =>
            {
                var tenant = sp.GetRequiredService<TenantContext>();
                return Open(connections.Resolve(tenant.OrganizationCode, tenant.IsTestMode), tenant);
            });
            services.AddSingleton(config.Object);
            services.AddSingleton(numbers.Object);
            services.AddSingleton(Mock.Of<IBackgroundNotificationDispatcher>());
            services.AddSingleton(Mock.Of<StackExchange.Redis.IConnectionMultiplexer>());
            services.AddScoped<IReceiptService, ReceiptService>();
            services.AddScoped<IECitizenService>(sp => ActivatorUtilities.CreateInstance<ECitizenService>(sp, new HttpClient(Pesaflow)));
            services.AddScoped<PesaflowWebhookProcessor>();
            _services = services.BuildServiceProvider();
        }

        public TruLoadDbContext Open(string database, TenantContext? tenant = null) =>
            new(new DbContextOptionsBuilder<TruLoadDbContext>().UseInMemoryDatabase($"{_id}:{database}").Options, tenant ?? new TenantContext());

        public async Task<Guid> AddInvoiceAsync(string database, string? bill = Bill, string invoiceNo = InvoiceNo, string status = "pending")
        {
            await using var db = Open(database);
            var org = new Organization { Id = Guid.NewGuid(), Code = "KURA", Name = "KURA" };
            var invoice = new Invoice
            {
                Id = Guid.NewGuid(), OrganizationId = org.Id, InvoiceNo = invoiceNo, AmountDue = 40000m,
                Currency = "KES", Status = status, PesaflowInvoiceNumber = bill
            };
            db.AddRange(org, invoice);
            await db.SaveChangesAsync();
            return invoice.Id;
        }

        public async Task<WebhookProcessingResult> NotifyAsync(string body)
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<PesaflowWebhookProcessor>().ProcessAsync(PesaflowIpnParser.Parse(body));
        }

        public string Sign(string bill, string amount)
        {
            using var scope = _services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<IECitizenService>().ComputeSecureHash($"{bill}{amount}s", "k");
        }

        public string Form(string amount, string? signedAmount = null, string reference = "SLK4X9QW2T", string bill = Bill, string invoiceNo = InvoiceNo) =>
            $"payment_channel=MPESA&client_invoice_ref={invoiceNo}&payment_reference={reference}&currency=KES&amount_paid={amount}" +
            $"&status=SUCCESS&invoice_number={bill}&payment_date=2026-12-17T10%3A00%3A00Z&token_hash={Uri.EscapeDataString(Sign(bill, signedAmount ?? amount))}";

        public async Task<(Invoice Invoice, List<Receipt> Receipts)> ReadAsync(string database, Guid id)
        {
            await using var db = Open(database);
            return (await db.Invoices.SingleAsync(i => i.Id == id), await db.Receipts.Where(r => r.InvoiceId == id).ToListAsync());
        }
    }

    [Fact]
    public async Task SignedForm_PaysTheInvoice_InTheTenantsOwnDatabase()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("kuraweigh");

        (await world.NotifyAsync(world.Form("40000"))).Should().Be(WebhookProcessingResult.Success);

        var (invoice, receipts) = await world.ReadAsync("kuraweigh", id);
        invoice.Status.Should().Be("paid");
        receipts.Should().ContainSingle().Which.Should().BeEquivalentTo(
            new { AmountPaid = 40000m, TransactionReference = "SLK4X9QW2T", PaymentChannel = "MPESA" });
        world.Pesaflow.Asked.Should().BeEmpty();

        await using var db = world.Open("kuraweigh");
        var callback = await db.PaymentCallbacks.SingleAsync();
        callback.SignatureVerified.Should().BeTrue();
        callback.PaymentDate!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("40000.0", "40000.00")]
    [InlineData("40000.00", "40000")]
    [InlineData("40,000.00", "40000.00")]
    public async Task Signature_IsAcceptedInAnyAmountFormat(string sent, string signed)
    {
        var world = new World();
        await world.AddInvoiceAsync("kuraweigh");

        await world.NotifyAsync(world.Form(sent, signed));

        await using var db = world.Open("kuraweigh");
        (await db.PaymentCallbacks.SingleAsync()).SignatureVerified.Should().BeTrue();
    }

    [Fact]
    public async Task Json_IsReadLikeAForm_AndTheServiceFeeIsLeftOut()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("kuraweigh");
        var body = $$"""{"client_invoice_ref":"{{InvoiceNo}}","invoice_number":"{{Bill}}","amount_paid":40050,"status":"paid","currency":"KES","payment_reference":"REF1","token_hash":"{{world.Sign(Bill, "40050")}}"}""";

        (await world.NotifyAsync(body)).Should().Be(WebhookProcessingResult.Success);

        (await world.ReadAsync("kuraweigh", id)).Receipts.Should().ContainSingle().Which.AmountPaid.Should().Be(40000m);
    }

    [Fact]
    public async Task Repeats_AndAlreadyPaidInvoices_AddNoReceipt()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("kuraweigh");
        await world.NotifyAsync(world.Form("40000"));

        (await world.NotifyAsync(world.Form("40000"))).Should().Be(WebhookProcessingResult.AlreadyProcessed);
        (await world.NotifyAsync(world.Form("40000", reference: "OTHERREF"))).Should().Be(WebhookProcessingResult.AlreadyProcessed);

        (await world.ReadAsync("kuraweigh", id)).Receipts.Should().HaveCount(1);
    }

    [Fact]
    public async Task PartPayments_AreTotals_AndOnlyTheLastOneMarksTheInvoicePaid()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("kuraweigh");

        await world.NotifyAsync(world.Form("25000", reference: ""));
        (await world.ReadAsync("kuraweigh", id)).Invoice.Status.Should().Be("pending");
        (await world.NotifyAsync(world.Form("25000", reference: ""))).Should().Be(WebhookProcessingResult.AlreadyProcessed);

        (await world.NotifyAsync(world.Form("40000", reference: ""))).Should().Be(WebhookProcessingResult.Success);

        var (invoice, receipts) = await world.ReadAsync("kuraweigh", id);
        invoice.Status.Should().Be("paid");
        receipts.Select(r => r.AmountPaid).Should().BeEquivalentTo([25000m, 15000m]);
        receipts.Select(r => r.TransactionReference).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Unsigned_IsRefused_UnlessECitizenConfirmsThePayment()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("kuraweigh");
        var body = $"client_invoice_ref={InvoiceNo}&invoice_number={Bill}&amount_paid=40000&status=SUCCESS&payment_reference=FAKE";

        (await world.NotifyAsync(body)).Should().Be(WebhookProcessingResult.InvalidSignature);
        (await world.ReadAsync("kuraweigh", id)).Receipts.Should().BeEmpty();

        world.Pesaflow.Status[Bill] = "{\"status\":\"paid\",\"amount_paid\":\"40050.00\"}";
        (await world.NotifyAsync(body)).Should().Be(WebhookProcessingResult.Success);

        var receipt = (await world.ReadAsync("kuraweigh", id)).Receipts.Should().ContainSingle().Subject;
        receipt.AmountPaid.Should().Be(40000m);
        receipt.TransactionReference.Should().Be(Bill, "nothing from an unsigned notification is written on a receipt");
    }

    [Fact]
    public async Task SignedForAnotherBill_DoesNotPayThisInvoice()
    {
        var world = new World();
        var other = await world.AddInvoiceAsync("kuraweigh");
        var noBill = await world.AddInvoiceAsync("kuraweigh", bill: null, invoiceNo: "KURAINV-2026-000102");

        // A genuine signature for a bill that is not ours, pointed at our invoice reference.
        world.Pesaflow.Status["FOREIGN"] = "{\"status\":\"paid\",\"amount_paid\":\"40000\",\"client_invoice_ref\":\"SOMEONE-ELSE\"}";
        await world.NotifyAsync(world.Form("40000", bill: "FOREIGN", invoiceNo: InvoiceNo));
        await world.NotifyAsync(world.Form("40000", bill: "FOREIGN", invoiceNo: "KURAINV-2026-000102"));

        (await world.ReadAsync("kuraweigh", other)).Receipts.Should().BeEmpty();
        (await world.ReadAsync("kuraweigh", noBill)).Receipts.Should().BeEmpty();
    }

    [Fact]
    public async Task SharedDatabaseCopyOfATenant_IsHandledInTheSharedDatabase()
    {
        var world = new World();
        var id = await world.AddInvoiceAsync("shared", bill: "TESTBILL");

        (await world.NotifyAsync(world.Form("40000", bill: "TESTBILL"))).Should().Be(WebhookProcessingResult.Success);

        (await world.ReadAsync("shared", id)).Invoice.Status.Should().Be("paid");
    }

    [Fact]
    public async Task PaymentAlreadyCreditedToAnotherInvoice_IsNotRecordedAgain()
    {
        var world = new World();
        var credited = await world.AddInvoiceAsync("kuraweigh", bill: "B1", invoiceNo: "A-1", status: "paid");
        var id = await world.AddInvoiceAsync("kuraweigh");
        await using (var db = world.Open("kuraweigh"))
        {
            db.Receipts.Add(new Receipt
            {
                Id = Guid.NewGuid(), InvoiceId = credited, ReceiptNo = "R-0", AmountPaid = 40000m, PaymentMethod = "pesaflow",
                TransactionReference = "B1", AlternateReference = Bill, IdempotencyKey = Guid.NewGuid()
            });
            await db.SaveChangesAsync();
        }

        (await world.NotifyAsync(world.Form("40000"))).Should().Be(WebhookProcessingResult.AlreadyProcessed);

        (await world.ReadAsync("kuraweigh", id)).Receipts.Should().BeEmpty();
    }

    [Fact]
    public async Task UnknownNotification_IsKeptWithItsBody()
    {
        var world = new World();

        (await world.NotifyAsync("billRef=ABC&paid=1")).Should().Be(WebhookProcessingResult.InvoiceNotFound);

        await using var db = world.Open("shared");
        (await db.PaymentCallbacks.SingleAsync()).RawPayload.Should().Be("billRef=ABC&paid=1");
    }
}
