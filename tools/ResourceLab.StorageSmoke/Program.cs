using System.Net;
using System.Security.Cryptography;
using System.Text;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Configuration;

namespace ResourceLab.StorageSmoke;

internal static class Program
{
    private sealed record CapabilityResult(string Id, string Name, string Status, string Detail);

    public static async Task<int> Main(string[] args)
    {
        var results = new List<CapabilityResult>();

        try
        {
            var configuration = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false, reloadOnChange: false)
                .AddUserSecrets<ObjectStorageOptions>(optional: true)
                .AddEnvironmentVariables()
                .Build();

            var options = new ObjectStorageOptions();
            configuration.GetSection(ObjectStorageOptions.SectionName).Bind(options);

            ApplyCliOverrides(args, options);

            options.ValidateConfig();
            var guard = new StorageBoundaryGuard(options.BasePrefix, options.WriteEnabled, options.DeleteEnabled);
            options.ValidateCredentials();

            var s3Config = new AmazonS3Config
            {
                ServiceURL = options.ServiceUrl,
                ForcePathStyle = options.ForcePathStyle,
                AuthenticationRegion = options.Region
            };

            var credentials = new BasicAWSCredentials(options.AccessKey, options.SecretKey);
            using var client = new AmazonS3Client(credentials, s3Config);

            Console.WriteLine($"Endpoint: {options.ServiceUrl} | Bucket: {options.BucketName} | Region: {options.Region} | ForcePathStyle: {options.ForcePathStyle} | BasePrefix: {guard.BasePrefix}");
            Console.WriteLine($"Flags: WriteEnabled={guard.WriteEnabled} | DeleteEnabled={guard.DeleteEnabled} | PresignedExpiry={options.PresignedExpirySeconds}s");
            Console.WriteLine();

            // 1A-R1: Scoped LIST
            var listPrefix = guard.EnsureListPrefix(options.BasePrefix);
            var listPass = await RunListCheckAsync(client, options.BucketName, listPrefix, options.ListMaxKeys, guard, results);
            if (!listPass)
            {
                AddRemainingAsNotRun(results, includeWrite: true, includeDelete: true);
                PrintSummary(results);
                return 1;
            }

            if (!guard.WriteEnabled)
            {
                AddRemainingAsNotRun(results, includeWrite: true, includeDelete: true);
                PrintSummary(results);
                return 0;
            }

            var runId = $"{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..23];
            var smokeKey = guard.CreateScopedSmokeKey(runId, "smoke.txt");
            var payloadText = $"ResourceLab Smoke Test | run={runId} | utc={DateTime.UtcNow:O}\n";
            var payloadBytes = Encoding.UTF8.GetBytes(payloadText);
            var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(payloadBytes));

            // 1A-W1: PUT
            var putPass = await RunPutCheckAsync(client, options.BucketName, smokeKey, payloadBytes, guard, results);
            if (!putPass)
            {
                AddRemainingAsNotRun(results, includeWrite: false, includeDelete: true, skipFromHead: true);
                PrintSummary(results);
                return 1;
            }

            // 1A-W2: HEAD
            await RunHeadCheckAsync(client, options.BucketName, smokeKey, payloadBytes.Length, results);

            // 1A-W3: GET + SHA-256
            await RunGetCheckAsync(client, options.BucketName, smokeKey, expectedSha256, results);

            // 1A-W4: Presigned GET + expiry
            await RunPresignedGetCheckAsync(client, options.BucketName, smokeKey, expectedSha256, options.PresignedExpirySeconds, results);

            // 1A-D1: DELETE + HEAD 404
            if (!guard.DeleteEnabled)
            {
                results.Add(new CapabilityResult("1A-D1", "DELETE + HEAD 404 verify", "NOT RUN", $"DeleteEnabled=false; smoke key left at '{smokeKey}'."));
            }
            else
            {
                await RunDeleteCheckAsync(client, options.BucketName, smokeKey, guard, results);
            }

            PrintSummary(results);
            return results.Any(r => r.Status == "FAIL") ? 1 : 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[ABORTED] {ex.GetType().Name}: {ex.Message}");
            if (results.Count > 0)
            {
                PrintSummary(results);
            }
            return 1;
        }
    }

    private static void ApplyCliOverrides(string[] args, ObjectStorageOptions options)
    {
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--allow-write":
                    options.WriteEnabled = true;
                    break;
                case "--allow-delete":
                    options.DeleteEnabled = true;
                    break;
                case "--prefix" when i + 1 < args.Length:
                    options.BasePrefix = args[++i];
                    break;
                case "--region" when i + 1 < args.Length:
                    options.Region = args[++i];
                    break;
                case "--force-path-style" when i + 1 < args.Length:
                    if (!bool.TryParse(args[++i], out var fps))
                    {
                        throw new ArgumentException("Invalid boolean for --force-path-style.");
                    }
                    options.ForcePathStyle = fps;
                    break;
                case "--expiry" when i + 1 < args.Length:
                    if (!int.TryParse(args[++i], out var exp))
                    {
                        throw new ArgumentException("Invalid integer for --expiry.");
                    }
                    options.PresignedExpirySeconds = exp;
                    break;
                default:
                    throw new ArgumentException($"Unknown or incomplete CLI argument '{args[i]}'.");
            }
        }
    }

    private static async Task<bool> RunListCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string prefix,
        int maxKeys,
        StorageBoundaryGuard guard,
        List<CapabilityResult> results)
    {
        try
        {
            var response = await client.ListObjectsV2Async(new ListObjectsV2Request
            {
                BucketName = bucketName,
                Prefix = prefix,
                MaxKeys = maxKeys
            });

            var keys = response.S3Objects?.Select(o => o.Key).ToList() ?? [];
            var outOfBounds = keys.Where(k => !k.StartsWith(guard.BasePrefix, StringComparison.Ordinal)).ToList();
            if (outOfBounds.Count > 0)
            {
                results.Add(new CapabilityResult("1A-R1", "SDK Connect + Scoped LIST", "FAIL",
                    $"Returned {outOfBounds.Count} key(s) outside '{guard.BasePrefix}'."));
                return false;
            }

            results.Add(new CapabilityResult("1A-R1", "SDK Connect + Scoped LIST", "PASS",
                $"HTTP {(int)response.HttpStatusCode}; KeyCount={keys.Count}; Prefix='{prefix}'."));
            return true;
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-R1", "SDK Connect + Scoped LIST", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
            return false;
        }
    }

    private static async Task<bool> RunPutCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string key,
        byte[] payloadBytes,
        StorageBoundaryGuard guard,
        List<CapabilityResult> results)
    {
        try
        {
            guard.EnsureWriteAllowed(key);
            using var ms = new MemoryStream(payloadBytes);
            var response = await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucketName,
                Key = key,
                InputStream = ms,
                ContentType = "text/plain; charset=utf-8",
                AutoCloseStream = false
            });

            guard.TrackCreatedKey(key);
            results.Add(new CapabilityResult("1A-W1", "PUT sample object", "PASS",
                $"HTTP {(int)response.HttpStatusCode}; Key='{key}'; ETag={response.ETag}"));
            return true;
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-W1", "PUT sample object", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
            return false;
        }
    }

    private static async Task RunHeadCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string key,
        long expectedLength,
        List<CapabilityResult> results)
    {
        try
        {
            var meta = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
            {
                BucketName = bucketName,
                Key = key
            });

            var lengthMatch = meta.ContentLength == expectedLength;
            results.Add(new CapabilityResult(
                "1A-W2",
                "HEAD created object",
                lengthMatch ? "PASS" : "FAIL",
                $"HTTP {(int)meta.HttpStatusCode}; ContentLength={meta.ContentLength} (expected {expectedLength}); ContentType={meta.Headers.ContentType}"));
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-W2", "HEAD created object", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static async Task RunGetCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string key,
        string expectedSha256,
        List<CapabilityResult> results)
    {
        try
        {
            using var response = await client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = bucketName,
                Key = key
            });

            using var ms = new MemoryStream();
            await response.ResponseStream.CopyToAsync(ms);
            var actualSha256 = Convert.ToHexStringLower(SHA256.HashData(ms.ToArray()));
            var match = string.Equals(actualSha256, expectedSha256, StringComparison.Ordinal);

            results.Add(new CapabilityResult(
                "1A-W3",
                "GET + SHA-256 verify",
                match ? "PASS" : "FAIL",
                $"HTTP {(int)response.HttpStatusCode}; SHA256Match={match}; Actual={actualSha256[..12]}..."));
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-W3", "GET + SHA-256 verify", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static async Task RunPresignedGetCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string key,
        string expectedSha256,
        int expirySeconds,
        List<CapabilityResult> results)
    {
        try
        {
            var url = client.GetPreSignedURL(new GetPreSignedUrlRequest
            {
                BucketName = bucketName,
                Key = key,
                Verb = HttpVerb.GET,
                Expires = DateTime.UtcNow.AddSeconds(expirySeconds)
            });

            LogSafePresignedDiagnostics(url);

            using var http = new HttpClient();
            using var validResp = await http.GetAsync(url);
            var validBytes = await validResp.Content.ReadAsByteArrayAsync();
            var validSha = Convert.ToHexStringLower(SHA256.HashData(validBytes));
            var beforeOk = validResp.IsSuccessStatusCode && string.Equals(validSha, expectedSha256, StringComparison.Ordinal);

            if (!validResp.IsSuccessStatusCode)
            {
                var serverDate = validResp.Headers.Date?.ToString("O") ?? "none";
                var bodySnippet = Encoding.UTF8.GetString(validBytes)
                    .Replace('\r', ' ')
                    .Replace('\n', ' ')
                    .Trim();
                if (bodySnippet.Length > 300)
                {
                    bodySnippet = bodySnippet[..300] + "...";
                }

                Console.WriteLine($"Presigned BeforeExpiry failed: ServerDate={serverDate} | LocalUtc={DateTime.UtcNow:O}");
                Console.WriteLine($"BeforeExpiryBody={bodySnippet}");

                results.Add(new CapabilityResult(
                    "1A-W4",
                    "Presigned GET + expiry",
                    "FAIL",
                    $"BeforeExpiry={(int)validResp.StatusCode} (SHA256Match=False); AfterExpiry=skipped; Body={bodySnippet}"));
                return;
            }

            Console.WriteLine($"Waiting {expirySeconds + 3}s for presigned URL expiry check...");
            await Task.Delay(TimeSpan.FromSeconds(expirySeconds + 3));

            using var expiredResp = await http.GetAsync(url);
            var afterRejected = !expiredResp.IsSuccessStatusCode;

            var pass = beforeOk && afterRejected;
            results.Add(new CapabilityResult(
                "1A-W4",
                "Presigned GET + expiry",
                pass ? "PASS" : "FAIL",
                $"BeforeExpiry={(int)validResp.StatusCode} (SHA256Match={string.Equals(validSha, expectedSha256, StringComparison.Ordinal)}); AfterExpiry={(int)expiredResp.StatusCode}"));
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-W4", "Presigned GET + expiry", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static void LogSafePresignedDiagnostics(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            Console.WriteLine("Presigned target: <invalid-uri>");
            return;
        }

        Console.WriteLine($"Presigned target: {uri.Scheme}://{uri.Host}{uri.AbsolutePath}");

        var query = uri.Query.TrimStart('?');
        if (string.IsNullOrEmpty(query))
        {
            return;
        }

        var safeParams = new List<string>();
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            var rawKey = idx >= 0 ? pair[..idx] : pair;
            var rawVal = idx >= 0 ? pair[(idx + 1)..] : string.Empty;
            var decodedKey = Uri.UnescapeDataString(rawKey);

            if (string.Equals(decodedKey, "X-Amz-Signature", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.Equals(decodedKey, "X-Amz-Credential", StringComparison.OrdinalIgnoreCase))
            {
                var decodedVal = Uri.UnescapeDataString(rawVal);
                var slashIdx = decodedVal.IndexOf('/');
                var redactedVal = slashIdx >= 0 ? "<REDACTED>" + decodedVal[slashIdx..] : "<REDACTED>";
                safeParams.Add($"{decodedKey}={redactedVal}");
                continue;
            }

            if (decodedKey is "X-Amz-Algorithm" or "X-Amz-Date" or "X-Amz-Expires" or "X-Amz-SignedHeaders")
            {
                safeParams.Add($"{decodedKey}={Uri.UnescapeDataString(rawVal)}");
            }
        }

        if (safeParams.Count > 0)
        {
            Console.WriteLine("Presigned params: " + string.Join(" | ", safeParams));
        }
    }

    private static async Task RunDeleteCheckAsync(
        IAmazonS3 client,
        string bucketName,
        string key,
        StorageBoundaryGuard guard,
        List<CapabilityResult> results)
    {
        try
        {
            guard.EnsureDeleteAllowed(key);
            var delResp = await client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = bucketName,
                Key = key
            });

            var deleteMarker = string.IsNullOrWhiteSpace(delResp.DeleteMarker) ? "none" : delResp.DeleteMarker;

            try
            {
                await client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = bucketName,
                    Key = key
                });

                results.Add(new CapabilityResult("1A-D1", "DELETE + HEAD 404 verify", "FAIL",
                    $"DELETE HTTP {(int)delResp.HttpStatusCode} (DeleteMarker={deleteMarker}), but subsequent HEAD still succeeded."));
            }
            catch (AmazonS3Exception s3Ex) when (s3Ex.StatusCode == HttpStatusCode.NotFound)
            {
                results.Add(new CapabilityResult("1A-D1", "DELETE + HEAD 404 verify", "PASS",
                    $"DELETE HTTP {(int)delResp.HttpStatusCode} (DeleteMarker={deleteMarker}); HEAD returned 404 NotFound."));
            }
        }
        catch (Exception ex)
        {
            results.Add(new CapabilityResult("1A-D1", "DELETE + HEAD 404 verify", "FAIL",
                $"{ex.GetType().Name}: {ex.Message}"));
        }
    }

    private static void AddRemainingAsNotRun(
        List<CapabilityResult> results,
        bool includeWrite,
        bool includeDelete,
        bool skipFromHead = false)
    {
        if (includeWrite)
        {
            results.Add(new CapabilityResult("1A-W1", "PUT sample object", "NOT RUN", "WriteEnabled=false or earlier step failed."));
        }

        if (includeWrite || skipFromHead)
        {
            results.Add(new CapabilityResult("1A-W2", "HEAD created object", "NOT RUN", "Skipped."));
            results.Add(new CapabilityResult("1A-W3", "GET + SHA-256 verify", "NOT RUN", "Skipped."));
            results.Add(new CapabilityResult("1A-W4", "Presigned GET + expiry", "NOT RUN", "Skipped."));
        }

        if (includeDelete)
        {
            results.Add(new CapabilityResult("1A-D1", "DELETE + HEAD 404 verify", "NOT RUN", "Skipped."));
        }
    }

    private static void PrintSummary(List<CapabilityResult> results)
    {
        Console.WriteLine();
        Console.WriteLine("=== 1A Storage Smoke Test Summary ===");
        foreach (var r in results)
        {
            Console.WriteLine($"[{r.Status,-7}] {r.Id} | {r.Name} | {r.Detail}");
        }
    }
}
