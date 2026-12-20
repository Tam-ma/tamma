using System.Net;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

namespace Tamma.ElsaServer.BrainFlows.Store;

/// <summary>Reads objects from the flow store. Tests use a fake.</summary>
public interface IBrainFlowObjectStore
{
    /// <summary>
    /// The object's bytes, or null when there is no such object. Throws <see cref="BrainFlowRefusedException"/>
    /// when the store cannot be read or the object is larger than <paramref name="maxBytes"/>.
    /// </summary>
    Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct);
}

/// <summary>The R2 bucket, over its S3 API with a read-only credential.</summary>
public sealed class S3BrainFlowObjectStore : IBrainFlowObjectStore, IDisposable
{
    private readonly AmazonS3Client _client;
    private readonly string _bucket;
    private readonly TimeSpan _deadline;

    /// <param name="deadline">The longest one object may take, its body and the retries included (default 45 seconds).</param>
    public S3BrainFlowObjectStore(BrainFlowStoreOptions options, TimeSpan? deadline = null)
    {
        _deadline = deadline ?? TimeSpan.FromSeconds(45);
        _bucket = options.Bucket;
        _client = new AmazonS3Client(
            new BasicAWSCredentials(options.AccessKeyId, options.SecretAccessKey),
            new AmazonS3Config
            {
                ServiceURL = options.Endpoint!.ToString(),
                AuthenticationRegion = "auto",
                ForcePathStyle = true,
                Timeout = TimeSpan.FromSeconds(10),
                MaxErrorRetry = 2,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
            });
    }

    public async Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct)
    {
        // The client's own timeout ends when the headers arrive; this one covers a body that stalls.
        using var timed = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timed.CancelAfter(_deadline);
        try
        {
            using var response = await _client.GetObjectAsync(new GetObjectRequest { BucketName = _bucket, Key = key }, timed.Token).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await response.ResponseStream.ReadAsync(chunk, timed.Token).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > maxBytes) throw new BrainFlowRefusedException(BrainFlowReasons.WrongHash, "larger than expected");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode == "NoSuchKey")
        {
            return null;
        }
        catch (AmazonServiceException ex) when (ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
        {
            throw new BrainFlowRefusedException(BrainFlowReasons.AccessDenied, ((int)ex.StatusCode).ToString());
        }
        catch (Exception ex) when (ex is not BrainFlowRefusedException && !ct.IsCancellationRequested)
        {
            throw new BrainFlowRefusedException(BrainFlowReasons.Unreachable,
                ex is AmazonServiceException { StatusCode: not 0 } s ? ((int)s.StatusCode).ToString() : ex.GetType().Name);
        }
    }

    public void Dispose() => _client.Dispose();
}
