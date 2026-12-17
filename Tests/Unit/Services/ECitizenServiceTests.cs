using FluentAssertions;
using Moq;
using Microsoft.Extensions.Logging;
using System.Net.Http;
using TruLoad.Backend.Services.Implementations.Financial;
using TruLoad.Backend.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Services;

public class ECitizenServiceTests
{
    [Fact]
    public void ComputeSecureHash_ShouldMatchPesaflowPythonReference()
    {
        // Arrange - values taken from Tests/e2e/compute_pesaflow_hash.py
        var apiKey = "hkW0lc/+xu9GA5Di";
        var apiSecret = "tgia2h6QEcwqPmJ1Uxv3V9I7cqf6Ub7X";
        var apiClientId = "588";
        var serviceId = "235330";
        var amount = "100";
        var clientIdNumber = "TEST-ID-001";
        var currency = "KES";
        var billRefNumber = "LOCAL-20260211135546";
        var billDesc = "Test Overload Fine";
        var clientName = "Test User";

        var dataString = string.Concat(apiClientId, amount, serviceId, clientIdNumber, currency, billRefNumber, billDesc, clientName, apiSecret);

        // Create service instance with minimal dependencies (not used by ComputeSecureHash)
        var httpClient = new HttpClient();
        var options = new DbContextOptionsBuilder<TruLoadDbContext>()
            .UseInMemoryDatabase(databaseName: "ECitizenServiceTests_Db")
            .Options;
        var db = new TruLoadDbContext(options);

        var mockTenantContext = Mock.Of<TruLoad.Backend.Middleware.ITenantContext>(t => t.OrganizationCode == "TEST");
        var svc = new ECitizenService(httpClient, db, Mock.Of<TruLoad.Backend.Services.Interfaces.System.IIntegrationConfigService>(),
            Mock.Of<TruLoad.Backend.Services.Interfaces.Financial.IReceiptService>(), Mock.Of<StackExchange.Redis.IConnectionMultiplexer>(),
            mockTenantContext,
            Mock.Of<TruLoad.Backend.Services.Interfaces.Infrastructure.IDocumentNumberService>(),
            Mock.Of<ILogger<ECitizenService>>());

        // Expected value from Python test (base64 of lowercase hex of HMAC-SHA256)
        var expected = "NjZkYzY1ODc3NjQzZmM2NDQyNzlhMjg4YjEzMTM1OTNkNjY3YjU1NTE0NzNmNTRkODA0Y2U5NTgyYTAxODczZQ==";

        // Act
        var actual = svc.ComputeSecureHash(dataString, apiKey);

        // Assert
        actual.Should().Be(expected);
    }

    private const string TakenBody = "{\"status\":422,\"message\":\"client_invoice_ref: BillRefNumber already taken. Create a new invoice\"}";
    private const string CreatedBody = "{\"invoice_number\":\"NEWBILL1\",\"invoice_link\":\"https://pay.example/NEWBILL1\",\"commission\":\"50\",\"amount_net\":\"40000\",\"amount_expected\":\"40050\"}";

    /// <summary>Answers like Pesaflow: 422 for references it already holds, a new bill otherwise.</summary>
    private sealed class FakePesaflow(params string[] takenRefs) : HttpMessageHandler
    {
        public List<string> Refs { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            var billRef = form["billRefNumber"]!;
            Refs.Add(billRef);
            var taken = takenRefs.Contains(billRef);
            return new HttpResponseMessage(taken ? System.Net.HttpStatusCode.UnprocessableEntity : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(taken ? TakenBody : CreatedBody)
            };
        }
    }

    private static async Task<(ECitizenService Service, TruLoadDbContext Db, Guid InvoiceId)> ArrangeCheckoutAsync(
        FakePesaflow pesaflow, string status = "pending", string? billNo = null, string? link = null)
    {
        var db = new TruLoadDbContext(new DbContextOptionsBuilder<TruLoadDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var invoice = new TruLoad.Backend.Models.Financial.Invoice
        {
            Id = Guid.NewGuid(), OrganizationId = Guid.NewGuid(), InvoiceNo = "INV-2026-000006",
            AmountDue = 40000m, Currency = "KES", Status = status,
            PesaflowInvoiceNumber = billNo, PesaflowPaymentLink = link
        };
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var config = new Mock<TruLoad.Backend.Services.Interfaces.System.IIntegrationConfigService>();
        config.Setup(c => c.GetDecryptedCredentialsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string> { ["ApiKey"] = "k", ["ApiSecret"] = "s", ["ApiClientId"] = "1" });
        config.Setup(c => c.GetByProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TruLoad.Backend.DTOs.Financial.IntegrationConfigDto { BaseUrl = "https://pesaflow.example", Environment = "production" });

        var next = 6;
        var numbers = new Mock<TruLoad.Backend.Services.Interfaces.Infrastructure.IDocumentNumberService>();
        numbers.Setup(n => n.GenerateNumberAsync(invoice.OrganizationId, null, "invoice", null, null))
            .ReturnsAsync(() => $"INV-2026-{++next:D6}");

        var service = new ECitizenService(new HttpClient(pesaflow), db, config.Object,
            Mock.Of<TruLoad.Backend.Services.Interfaces.Financial.IReceiptService>(), Mock.Of<StackExchange.Redis.IConnectionMultiplexer>(),
            Mock.Of<TruLoad.Backend.Middleware.ITenantContext>(t => t.OrganizationCode == "KURA"),
            numbers.Object, Mock.Of<ILogger<ECitizenService>>());
        return (service, db, invoice.Id);
    }

    private static TruLoad.Backend.DTOs.Financial.CreatePesaflowInvoiceRequest Checkout(Guid id) =>
        new() { LocalInvoiceId = id, ClientName = "Test Payer" };

    [Fact]
    public async Task Checkout_WhenBillRefTaken_RenumbersUntilAFreeReference()
    {
        var pesaflow = new FakePesaflow("INV-2026-000006", "INV-2026-000007");
        var (service, db, id) = await ArrangeCheckoutAsync(pesaflow);

        var result = await service.CreatePesaflowInvoiceAsync(Checkout(id));

        result.Success.Should().BeTrue();
        pesaflow.Refs.Should().Equal("INV-2026-000006", "INV-2026-000007", "INV-2026-000008");
        var saved = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id);
        saved.InvoiceNo.Should().Be("INV-2026-000008");
        saved.PesaflowInvoiceNumber.Should().Be("NEWBILL1");
    }

    [Fact]
    public async Task Checkout_WhenInvoiceAlreadyHasABill_ReusesItAndKeepsTheNumber()
    {
        var pesaflow = new FakePesaflow("INV-2026-000006");
        var (service, db, id) = await ArrangeCheckoutAsync(pesaflow, billNo: "OWNBILL", link: "https://pay.example/OWNBILL");

        var result = await service.CreatePesaflowInvoiceAsync(Checkout(id));

        result.Success.Should().BeTrue();
        result.PaymentLink.Should().Be("https://pay.example/OWNBILL");
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id)).InvoiceNo.Should().Be("INV-2026-000006");
    }

    [Fact]
    public async Task Checkout_WhenInvoiceIsPaid_NeverRenumbers()
    {
        var pesaflow = new FakePesaflow("INV-2026-000006");
        var (service, db, id) = await ArrangeCheckoutAsync(pesaflow, status: "paid");

        var result = await service.CreatePesaflowInvoiceAsync(Checkout(id));

        result.Success.Should().BeFalse();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id)).InvoiceNo.Should().Be("INV-2026-000006");
    }
}
