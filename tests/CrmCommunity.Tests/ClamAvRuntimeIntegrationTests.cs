using System.Text;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Security;
using Xunit.Abstractions;

namespace CrmCommunity.Tests;

public sealed class ClamAvRuntimeIntegrationTests
{
    private readonly ITestOutputHelper _output;

    public ClamAvRuntimeIntegrationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static bool ShouldRun() =>
        string.Equals(Environment.GetEnvironmentVariable("RUN_CLAMAV_TESTS"), "1", StringComparison.Ordinal);

    private static ClamAvMalwareScanner CreateScanner() =>
        new(Microsoft.Extensions.Options.Options.Create(new MalwareScannerOptions
        {
            Host = "127.0.0.1",
            Port = 3310,
            TimeoutSeconds = 30,
            ChunkSizeBytes = 65536,
            FailClosed = true
        }));

    [Fact]
    public async Task ScanFileAsync_RealClamd_CleanPdf_ReturnsClean()
    {
        if (!ShouldRun())
        {
            return;
        }

        var tempFile = Path.Combine(Path.GetTempPath(), $"clam-clean-{Guid.NewGuid():N}.pdf");
        try
        {
            await File.WriteAllBytesAsync(tempFile, "%PDF-1.7\n%clean-test\n"u8.ToArray());
            var result = await CreateScanner().ScanFileAsync(tempFile);
            _output.WriteLine($"Clean PDF -> Verdict={result.Verdict}; Detail={result.Detail}");

            Assert.Equal(MalwareScanVerdict.Clean, result.Verdict);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Fact]
    public async Task ScanStreamAsync_RealClamd_EicarPayload_ReturnsInfected()
    {
        if (!ShouldRun())
        {
            return;
        }

        var eicar = "X5O!P%@AP[4\\PZX54(P^)7CC)7}$" + "EICAR-STANDARD-ANTIVIRUS-TEST-FILE!$H+H*";
        await using var ms = new MemoryStream(Encoding.ASCII.GetBytes(eicar));

        var result = await CreateScanner().ScanStreamAsync(ms);
        _output.WriteLine($"EICAR -> Verdict={result.Verdict}; Signature={result.SignatureName}; Detail={result.Detail}");

        Assert.Equal(MalwareScanVerdict.Infected, result.Verdict);
        Assert.False(string.IsNullOrWhiteSpace(result.SignatureName));
    }
}
