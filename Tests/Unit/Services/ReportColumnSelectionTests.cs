using System.Text;
using TruLoad.Backend.DTOs.Reporting;
using TruLoad.Backend.Services.Implementations.Reporting;
using Xunit;

namespace TruLoad.Backend.Tests.Unit.Services;

public class ReportColumnSelectionTests
{
    private sealed class Generator : BaseReportGenerator
    {
        public override string Module => "test";
        public override List<ReportDefinitionDto> GetDefinitions() => [];
        public override Task<ReportResult> GenerateAsync(
            string reportType, ReportFilterParams filters, string format, CancellationToken ct = default)
            => throw new NotSupportedException();

        public static (string[] Headers, List<string[]> Rows) Select(string[] headers, string[][] rows, params string[] keys)
            => ApplyColumnSelection(headers, rows, keys);
    }

    private static readonly string[] Headers = ["Ticket #", "Station", "GVW (kg)", "Fee (KES)"];
    private static readonly string[][] Rows = [["T1", "Kisumu", "9000", "40000"]];

    [Fact]
    public void Columns_come_out_in_the_order_they_were_picked()
    {
        var (headers, rows) = Generator.Select(Headers, Rows, "GVW (kg)", "Ticket #", "Station");

        Assert.Equal(["GVW (kg)", "Ticket #", "Station"], headers);
        Assert.Equal(["9000", "T1", "Kisumu"], rows[0]);
    }

    [Fact]
    public void Fee_finds_the_column_in_the_tenant_currency()
    {
        var (headers, rows) = Generator.Select(Headers, Rows, "Fee", "Station");

        Assert.Equal(["Fee (KES)", "Station"], headers);
        Assert.Equal(["40000", "Kisumu"], rows[0]);
    }

    [Fact]
    public void A_unit_is_not_mistaken_for_a_currency()
    {
        var (headers, _) = Generator.Select(Headers, Rows, "GVW", "Station");

        Assert.Equal(["Station"], headers);
    }

    [Theory]
    [InlineData("=1+1", "'=1+1")]
    [InlineData("@cmd", "'@cmd")]
    [InlineData("-2+3", "'-2+3")]
    [InlineData("-250", "-250")]
    [InlineData("-2.5%", "-2.5%")]
    [InlineData("+254700000000", "+254700000000")]
    [InlineData("-", "-")]
    public void Csv_cells_never_open_as_formulas(string value, string expected)
    {
        var csv = Encoding.UTF8.GetString(BaseReportGenerator.GenerateCsv(["A"], [[value]]));

        Assert.Equal(expected, csv.Split('\n')[1].TrimEnd('\r'));
    }
}
