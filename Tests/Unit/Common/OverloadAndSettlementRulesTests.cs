using FluentAssertions;
using TruLoad.Backend.Common;
using TruLoad.Backend.Services.BackgroundJobs;
using TruLoad.Backend.Services.Implementations.Prosecution;
using TruLoad.Backend.Services.Implementations.Reporting;
using Xunit;

namespace Truload.Backend.Tests.Unit.Common;

/// <summary>
/// The gross / axle overload split, the KURA template status, the settlement settings defaults
/// and signature image checks.
/// </summary>
public class OverloadAndSettlementRulesTests
{
    [Theory]
    [InlineData(0, 0, "none")]
    [InlineData(500, 0, "gross")]
    [InlineData(0, 1, "axle")]
    [InlineData(1200, 2, "both")]
    public void Classify_SplitsGrossAndAxle(int grossKg, int groups, string expected) =>
        OverloadTypes.Classify(grossKg, groups).Should().Be(expected);

    [Fact]
    public void GrossAndAxleHelpers_CountBothInEach()
    {
        OverloadTypes.IsGross("both").Should().BeTrue();
        OverloadTypes.IsAxle("both").Should().BeTrue();
        OverloadTypes.IsGross("axle").Should().BeFalse();
        OverloadTypes.IsAxle("gross").Should().BeFalse();
        OverloadTypes.IsGross(null).Should().BeFalse();
    }

    [Fact]
    public void ApplyFilter_Gross_IncludesBothAndLegacyOverloaded_ExcludesAxleOnly()
    {
        var rows = new[]
        {
            Row("gross", "Overloaded"), Row("both", "Overloaded"), Row("axle", "Warning"),
            Row("none", "Compliant"), Row(null, "Overloaded"), Row(null, "Warning")
        }.AsQueryable();

        OverloadTypes.ApplyFilter(rows, "gross").Count().Should().Be(3);
        OverloadTypes.ApplyFilter(rows, "axle_only").Count().Should().Be(2);
        OverloadTypes.ApplyFilter(rows, "both").Count().Should().Be(1);
        OverloadTypes.ApplyFilter(rows, "any").Count().Should().Be(5);
        OverloadTypes.ApplyFilter(rows, "nonsense").Count().Should().Be(6);
    }

    [Fact]
    public void ReportingMode_ConfiguredValueWins()
    {
        OverloadReportingMode.Resolve("{\"overload_reporting_mode\":\"split\"}", "TRAFFIC_ACT").Should().Be("split");
        OverloadReportingMode.Resolve("{\"overload_reporting_mode\":\"gross\"}", "EAC_ACT").Should().Be("gross");
        OverloadReportingMode.Resolve("{\"overload_reporting_mode\":\"bogus\"}", "TRAFFIC_ACT").Should().Be("gross");
    }

    [Fact]
    public void ReportingMode_DefaultsFromAct()
    {
        OverloadReportingMode.Resolve(null, "TRAFFIC_ACT").Should().Be(OverloadReportingMode.GrossOnly);
        OverloadReportingMode.Resolve(null, "EAC_ACT").Should().Be(OverloadReportingMode.Split);
    }

    [Theory]
    [InlineData("Overloaded", 30000, 26000, 1000, "Overloaded and charged")]
    [InlineData("Warning", 26300, 26000, 0, "Within Permissible Tolerance")] // axle over, gross inside tolerance
    [InlineData("Compliant", 27000, 26000, 0, "Within Permissible Tolerance")]
    [InlineData("Compliant", 25000, 26000, 0, "Ok")]
    [InlineData("Pending", 0, 0, 0, "Pending")]
    public void KuraTemplateStatus_IsDecidedOnGross(string status, int gvw, int permissible, int grossOverload, string expected) =>
        ReportStatusColors.ToSampleTemplateStatus(status, gvw, permissible, grossOverload).Should().Be(expected);

    [Fact]
    public void BackfillFallback_UsesLegacyStatus()
    {
        OverloadTypeBackfillJob.FallbackType("Overloaded", 800).Should().Be("gross");
        OverloadTypeBackfillJob.FallbackType("Warning", 0).Should().Be("axle");
        OverloadTypeBackfillJob.FallbackType("Compliant", 0).Should().Be("none");
    }

    [Fact]
    public void SettlementSettings_DefaultOnForTrafficAct_OffForEac_AndTenantValueWins()
    {
        SettlementSettings.From(null, "TRAFFIC_ACT").RequiredBeforeInvoice.Should().BeTrue();
        SettlementSettings.From(null, "EAC_ACT").RequiredBeforeInvoice.Should().BeFalse();
        SettlementSettings.From("{\"settlement_required_before_invoice\":\"false\"}", "TRAFFIC_ACT").RequiredBeforeInvoice.Should().BeFalse();

        var defaults = SettlementSettings.From(null, "TRAFFIC_ACT");
        defaults.OffenceTextDriver.Should().Contain("section 56(1)");
        defaults.OffenceTextOwner.Should().Contain("section 55(2)");
        defaults.RepeatOffenderBasis.Should().Be(SettlementSettings.RepeatBasisVehicle);

        SettlementSettings.From("{\"settlement_offence_text_driver\":\"\"}", "TRAFFIC_ACT")
            .OffenceTextDriver.Should().Be(SettlementSettings.DefaultOffenceTextDriver, "an empty value restores the default wording");
    }

    [Fact]
    public void DecodePng_AcceptsPng_RejectsOtherContent()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        SignatureService.DecodePng("data:image/png;base64," + Convert.ToBase64String(png)).Should().Equal(png);

        var notPng = Convert.ToBase64String(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9 });
        FluentActions.Invoking(() => SignatureService.DecodePng("data:image/png;base64," + notPng)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => SignatureService.DecodePng("data:image/svg+xml;base64," + notPng)).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => SignatureService.DecodePng("not a data url")).Should().Throw<ArgumentException>();
    }

    private static TruLoad.Backend.Models.Weighing.WeighingTransaction Row(string? type, string status) =>
        new() { OverloadType = type, ControlStatus = status };
}
