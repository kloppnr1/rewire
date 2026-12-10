using DataMigration.Output;
using DataMigration.ToSonWin;

namespace DataMigration.OpsCli.Tests.Services;

public sealed class SonWinExchangeChangesTests
{
    private static readonly string[] Header = ["Kunde_Nummer", "Mp_Nummer", "Produkt_Fast_Pris"];

    private static (IReadOnlyList<string>, IReadOnlyList<IReadOnlyList<string>>) Table(params string[][] rows) =>
        (Header, rows);

    [Fact]
    public void Without_a_previous_run_every_row_is_new()
    {
        var result = SonWinExchangeChanges.Compare(null, Table(["1", "mp1", "1.2"], ["2", "mp2", ""]));

        Assert.Equal(["Ændring", .. Header], result.Columns);
        Assert.All(result.Rows, r => Assert.Equal("Ny", r[0]));
        Assert.Equal(2, result.Rows.Count);
    }

    [Fact]
    public void New_changed_and_removed_metering_points_are_listed_and_unchanged_ones_left_out()
    {
        var previous = Table(["1", "mp1", "1.2"], ["1", "mp2", "1.0"], ["3", "mp3", "0.9"]);
        var current = Table(["1", "mp1", "1.2"], ["1", "mp2", "1.1"], ["4", "mp4", ""]);

        var rows = SonWinExchangeChanges.Compare(previous, current).Rows;

        Assert.Equal(3, rows.Count);
        Assert.Equal(["Ændret", "1", "mp2", "1.1"], rows[0]);
        Assert.Equal(["Ny", "4", "mp4", ""], rows[1]);
        Assert.Equal(["Fjernet", "3", "mp3", null], rows[2]);
    }

    [Fact]
    public void A_csv_written_by_the_row_writer_reads_back_the_same()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".csv");
        try
        {
            using (var w = new CsvRowWriter(path, Header, ';'))
            {
                w.WriteRow(["1", "a;b", "say \"hi\""]);
                w.WriteRow(["2", "line\r\nbreak", ""]);
            }
            var (header, rows) = CsvFile.Read(path, ';');
            Assert.Equal(Header, header);
            Assert.Equal(["1", "a;b", "say \"hi\""], rows[0]);
            Assert.Equal(["2", "line\r\nbreak", ""], rows[1]);
        }
        finally { File.Delete(path); }
    }
}
