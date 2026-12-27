using System.Text;
using System.Text.Json;
using ProbabilityAudit;

namespace Tests;

public sealed class AuditTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "prob-audit-" + Guid.NewGuid().ToString("N"));
    public AuditTests() => Directory.CreateDirectory(directory);
    private string Input(string content) { var path = Path.Combine(directory, Guid.NewGuid() + ".jsonl"); File.WriteAllText(path, content, new UTF8Encoding(false)); return path; }
    private static (int Code, string Output, string Error) Run(params string[] args) { using var output = new StringWriter(); using var error = new StringWriter(); var code = App.Run(args, output, error); return (code, output.ToString(), error.ToString()); }

    [Fact]
    public void ReorderingRowsCannotCreateAComparisonDelta()
    {
        var lines = Enumerable.Range(0, 100).Select(i => JsonSerializer.Serialize(
            new { id = $"case-{i}", probability = i == 0 ? 1 : 1e-9, label = false })).ToArray();
        var report = App.Compare(Input(string.Join('\n', lines)), Input(string.Join('\n', lines.Reverse())), 1);

        Assert.Equal(0, report.BrierScoreDifference);
        Assert.Equal(0, report.ExpectedCalibrationErrorDifference);
        Assert.NotEqual(report.Reference.InputSha256, report.Candidate.InputSha256);
    }

    [Fact]
    public void ProbabilitiesAtAndAroundRoundedBinEdgesRespectReportedBounds()
    {
        foreach (var count in new[] { 10, 25, 50, 100 })
        {
            var values = Enumerable.Range(1, count - 1).SelectMany(i =>
            {
                var boundary = (double)i / count;
                return new[] { Math.BitDecrement(boundary), boundary, Math.BitIncrement(boundary) };
            }).Append(0).Append(1).ToArray();
            var path = Input(string.Join('\n', values.Select((p, i) =>
                JsonSerializer.Serialize(new { id = i.ToString(), probability = p, label = false }))));
            var report = App.Inspect(path, count);
            foreach (var bin in report.Bins)
            {
                var expected = values.Count(p => p >= bin.LowerInclusive && (p < bin.Upper || (bin.UpperInclusive && p == bin.Upper)));
                Assert.Equal(expected, bin.Count);
            }
        }
    }

    [Fact]
    public void DecimalBoundaryContributesToTheCorrectCalibrationBin()
    {
        var path = Input("""
            {"id":"a","probability":0.29,"label":true}
            {"id":"b","probability":0.285,"label":false}
            """);
        var result = App.Inspect(path, 100);
        Assert.Equal(1, result.Bins[29].Positives);
        Assert.Equal((0.71 + 0.285) / 2, result.ExpectedCalibrationError, 12);
    }

    [Fact]
    public void HandComputedBinsBrierEceAndPreservation()
    {
        var path = Input("{\"id\":\"a\",\"probability\":0,\"label\":false}\n{\"id\":\"b\",\"probability\":0.5,\"label\":true}\n{\"id\":\"c\",\"probability\":1,\"label\":true}\n{\"id\":\"d\",\"probability\":0.5,\"label\":false}\n");
        var before = File.ReadAllBytes(path);
        var result = Run(path, "--bins", "2");
        Assert.Equal(0, result.Code);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal(4, root.GetProperty("rows").GetInt32());
        Assert.Equal(2, root.GetProperty("positives").GetInt32());
        Assert.Equal(0.125, root.GetProperty("brierScore").GetDouble(), 12);
        Assert.Equal(0, root.GetProperty("expectedCalibrationError").GetDouble(), 12);
        Assert.Equal(1, root.GetProperty("bins")[0].GetProperty("count").GetInt32());
        Assert.Equal(3, root.GetProperty("bins")[1].GetProperty("count").GetInt32());
        Assert.True(root.GetProperty("bins")[1].GetProperty("upperInclusive").GetBoolean());
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.DoesNotContain("\"id\"", result.Output);
    }

    [Fact]
    public void ComparisonMatchesReorderedIdsAndReportsCandidateMinusReference()
    {
        var reference = Input("{\"id\":\"a\",\"probability\":0,\"label\":false}\n{\"id\":\"b\",\"probability\":0.5,\"label\":true}\n");
        var candidate = Input("{\"id\":\"b\",\"probability\":1,\"label\":true}\n{\"id\":\"a\",\"probability\":0.5,\"label\":false}\n");
        var before = File.ReadAllBytes(reference); var after = File.ReadAllBytes(candidate);
        var result = Run("compare", reference, candidate, "--bins", "4");
        Assert.Equal(0, result.Code);
        using var json = JsonDocument.Parse(result.Output);
        var root = json.RootElement;
        Assert.Equal("candidate minus reference", root.GetProperty("differenceDirection").GetString());
        Assert.Equal(0.125, root.GetProperty("reference").GetProperty("brierScore").GetDouble(), 12);
        Assert.Equal(0.125, root.GetProperty("candidate").GetProperty("brierScore").GetDouble(), 12);
        Assert.Equal(0, root.GetProperty("brierScoreDifference").GetDouble(), 12);
        Assert.Equal(0.25, root.GetProperty("reference").GetProperty("expectedCalibrationError").GetDouble(), 12);
        Assert.Equal(0.25, root.GetProperty("candidate").GetProperty("expectedCalibrationError").GetDouble(), 12);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(before)).ToLowerInvariant(), root.GetProperty("reference").GetProperty("inputSha256").GetString());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(after)).ToLowerInvariant(), root.GetProperty("candidate").GetProperty("inputSha256").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("candidate").GetProperty("bins")[0].GetProperty("meanProbability").ValueKind);
        Assert.Equal(before, File.ReadAllBytes(reference)); Assert.Equal(after, File.ReadAllBytes(candidate));
        Assert.DoesNotContain("\"id\"", result.Output);
    }

    [Theory]
    [InlineData("{\"id\":\"a\",\"probability\":0.4,\"label\":false}")]
    [InlineData("{\"id\":\"b\",\"probability\":0.4,\"label\":true}")]
    [InlineData("{\"id\":\"A\",\"probability\":0.4,\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":0.4,\"label\":true}\n{\"id\":\"a\",\"probability\":0.4,\"label\":true}")]
    public void ComparisonRejectsMismatchesAndDuplicateIdsWithoutOutput(string candidate)
    {
        var reference = Input("{\"id\":\"a\",\"probability\":0.5,\"label\":true}");
        var result = Run("compare", reference, Input(candidate));
        Assert.Equal(2, result.Code); Assert.Empty(result.Output); Assert.NotEmpty(result.Error);
    }

    [Fact]
    public void ComparisonDifferenceHasExplicitSign()
    {
        var a = Input("{\"id\":\"a\",\"probability\":0.5,\"label\":true}");
        var b = Input("{\"id\":\"a\",\"probability\":1,\"label\":true}");
        var result = App.Compare(a, b, 2);
        Assert.Equal(-0.25, result.BrierScoreDifference, 12);
        Assert.Equal(-0.5, result.ExpectedCalibrationErrorDifference, 12);
    }

    [Fact]
    public void EmptyBinsAreExplicitAndBothEndpointsWork()
    {
        var result = App.Inspect(Input("{\"id\":\"a\",\"probability\":0,\"label\":false}\n{\"id\":\"b\",\"probability\":1,\"label\":true}\n"), 4);
        Assert.Equal(0, result.BrierScore);
        Assert.Equal(0, result.ExpectedCalibrationError);
        Assert.Null(result.Bins[1].MeanProbability);
        Assert.Null(result.Bins[1].PositiveRate);
        Assert.Equal(1, result.Bins[3].Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"id\":\"a\",\"probability\":0.5,\"label\":1}")]
    [InlineData("{\"id\":\"a\",\"probability\":-0.1,\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":1.1,\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":1e999,\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":\"0.5\",\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":0.5,\"label\":true,\"extra\":0}")]
    [InlineData("{\"id\":\"a\",\"probability\":0.5,\"probability\":0.6,\"label\":true}")]
    [InlineData("{\"id\":\"a\",\"probability\":0.5,\"label\":true}\n{\"id\":\"a\",\"probability\":0.5,\"label\":false}")]
    [InlineData("{\"id\":\"\\ud800\",\"probability\":0.5,\"label\":true}")]
    [InlineData("{not json}")]
    public void InvalidInputExitsTwoWithoutPartialJson(string text)
    {
        var result = Run(Input(text));
        Assert.Equal(2, result.Code);
        Assert.Empty(result.Output);
        Assert.NotEmpty(result.Error);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("101")]
    [InlineData("-1")]
    [InlineData("2.5")]
    public void InvalidBinCountIsArgumentError(string value) => Assert.Equal(2, Run("unused", "--bins", value).Code);

    [Fact]
    public void Utf8AndFileLimitsAreEnforced()
    {
        var path = Input(""); File.WriteAllBytes(path, [0xff]);
        Assert.Equal(2, Run(path).Code);
        using (var file = new FileStream(path, FileMode.Create)) file.SetLength(32L * 1024 * 1024 + 1);
        Assert.Equal(2, Run(path).Code);
    }

    [Fact]
    public void ByteHashIncludesBomAndWhitespace()
    {
        var path = Input("\ufeff{\"id\":\"a\",\"probability\":0.5,\"label\":true}\n");
        var result = App.Inspect(path, 1);
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant(), result.InputSha256);
    }

    public void Dispose() => Directory.Delete(directory, true);
}
