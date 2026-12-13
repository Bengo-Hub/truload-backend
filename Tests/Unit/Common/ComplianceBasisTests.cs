using FluentAssertions;
using TruLoad.Backend.Common;
using Xunit;

namespace Truload.Backend.Tests.Unit.Common;

/// <summary>
/// Compliance rate on each basis, using the case reported from the tickets page: 33 weighings,
/// 7 legal, 5 gross overloads and 21 axle overloads with the gross weight within its limit.
/// </summary>
public class ComplianceBasisTests
{
    private const int Total = 33, Legal = 7, Gross = 5, Axle = 21, AxleOnly = 21;

    [Theory]
    [InlineData(ComplianceBasis.Gvw, 28, 84.8)]
    [InlineData(ComplianceBasis.Axle, 12, 36.4)]
    [InlineData(ComplianceBasis.Combined, 7, 21.2)]
    [InlineData(ComplianceBasis.Strict, 7, 21.2)]
    public void Rate_follows_the_basis(string basis, int compliant, double rate)
    {
        ComplianceBasis.Compliant(basis, Total, Legal, Gross, Axle, AxleOnly).Should().Be(compliant);
        ComplianceBasis.Rate(basis, Total, Legal, Gross, Axle, AxleOnly).Should().Be((decimal)rate);
    }

    [Fact]
    public void Default_is_gvw_for_traffic_act_and_combined_for_eac()
    {
        ComplianceBasis.Resolve(null, OverloadReportingMode.GrossOnly).Should().Be(ComplianceBasis.Gvw);
        ComplianceBasis.Resolve(null, OverloadReportingMode.Split).Should().Be(ComplianceBasis.Combined);
        ComplianceBasis.Resolve("AXLE", OverloadReportingMode.GrossOnly).Should().Be(ComplianceBasis.Axle);
        ComplianceBasis.Resolve("nonsense", OverloadReportingMode.Split).Should().Be(ComplianceBasis.Combined);
    }

    [Fact]
    public void Empty_range_gives_zero_not_a_division_error()
    {
        ComplianceBasis.Rate(ComplianceBasis.Gvw, 0, 0, 0, 0, 0).Should().Be(0);
    }
}
