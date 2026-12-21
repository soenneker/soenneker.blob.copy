using System;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Azure.Storage.Sas;
using Microsoft.Extensions.Logging;
using Soenneker.Blob.Copy.Abstract;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.Utils.Delay;

namespace Soenneker.Blob.Copy;

/// <inheritdoc cref="IBlobCopyUtil"/>
public sealed class BlobCopyUtil : IBlobCopyUtil
{
    private static readonly Action<ILogger, string, Exception?> _logMissing =
        LoggerMessage.Define<string>(LogLevel.Error, default, "Attempted to copy a blob that does not exist: {source}", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, string, Exception?> _logStarted =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "File transfer started: {source} to {target}", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, string, Exception?> _logSkipped =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "Skipping copy from {source} to {target}.", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, string, Exception?> _logCompleted =
        LoggerMessage.Define<string, string>(LogLevel.Information, default, "File transfer from {source} to {target} completed", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, Exception?> _logWaiting =
        LoggerMessage.Define<string>(LogLevel.Debug, default, "Waiting on copy {uri} to finish...", new LogDefineOptions { SkipEnabledCheck = true });

    private static readonly Action<ILogger, string, Exception?> _logSameBlob =
        LoggerMessage.Define<string>(LogLevel.Warning, default, "Skipping a copy whose source and destination are the same blob: {uri}", new LogDefineOptions { SkipEnabledCheck = true });

    private readonly ILogger<BlobCopyUtil> _logger;

    public BlobCopyUtil(ILogger<BlobCopyUtil> logger)
    {
        _logger = logger;
    }

    public async ValueTask<CopyFromUriOperation?> ServerSideBlobCopy(BlobClient source, BlobClient target, CancellationToken cancellationToken = default)
    {
        if (!await source.ExistsAsync(cancellationToken)
                         .NoSync())
        {
            if (_logger.IsEnabled(LogLevel.Error))
                _logMissing(_logger, GetSafeUri(source.Uri), null);
            return null;
        }

        if (_logger.IsEnabled(LogLevel.Information))
            _logStarted(_logger, GetSafeUri(source.Uri), GetSafeUri(target.Uri), null);

        BlobContainerClient container = target.GetParentBlobContainerClient();
        if (!await container
                         .ExistsAsync(cancellationToken)
                         .NoSync())
        {
            await container
                .CreateIfNotExistsAsync(cancellationToken: cancellationToken)
                        .NoSync();
        }

        if (await target.ExistsAsync(cancellationToken)
                        .NoSync())
        {
            if (!await ShouldCopy(source, target, cancellationToken)
                    .NoSync())
            {
                if (_logger.IsEnabled(LogLevel.Information))
                    _logSkipped(_logger, source.Uri.AbsolutePath, target.Uri.AbsolutePath, null);
                return null;
            }

        }

        Uri sourceUri = source.CanGenerateSasUri
            ? source.GenerateSasUri(BlobSasPermissions.Read, DateTimeOffset.UtcNow.AddHours(1))
            : source.Uri;

        CopyFromUriOperation result = await target.StartCopyFromUriAsync(sourceUri, cancellationToken: cancellationToken)
                                                  .NoSync();

        await GetBlobCopyStatus(target, cancellationToken)
            .NoSync();

        if (_logger.IsEnabled(LogLevel.Information))
            _logCompleted(_logger, GetSafeUri(source.Uri), GetSafeUri(target.Uri), null);

        return result;
    }

    private async ValueTask GetBlobCopyStatus(BlobBaseClient blobClient, CancellationToken cancellationToken)
    {
        CopyStatus status = (await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken)
                                             .NoSync()).Value.CopyStatus;

        if (status == CopyStatus.Pending)
        {
            DateTimeOffset started = DateTimeOffset.UtcNow;

            TimeSpan fiveMin = TimeSpan.FromMinutes(5);

            while (status == CopyStatus.Pending)
            {
                if (DateTimeOffset.UtcNow.Subtract(started) > fiveMin)
                {
                    throw new TimeoutException($"Timed out while waiting for the blob copy at {GetSafeUri(blobClient.Uri)}.");
                }

                await DelayUtil.Delay(1000, _logger, cancellationToken)
                               .NoSync();

                status = (await blobClient.GetPropertiesAsync(cancellationToken: cancellationToken)
                                          .NoSync()).Value.CopyStatus;

                if (_logger.IsEnabled(LogLevel.Debug))
                    _logWaiting(_logger, GetSafeUri(blobClient.Uri), null);
            }
        }

        if (status != CopyStatus.Success)
        {
            throw new InvalidOperationException($"Blob copy at {GetSafeUri(blobClient.Uri)} finished with status {status}.");
        }
    }

    /// <summary>
    /// Determines whether a server-side copy would change the destination.
    /// </summary>
    private async ValueTask<bool> ShouldCopy(BlobBaseClient blobA, BlobBaseClient blobB, CancellationToken cancellationToken)
    {
        if (string.Equals(blobA.Uri.Host, blobB.Uri.Host, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(blobA.Uri.AbsolutePath, blobB.Uri.AbsolutePath, StringComparison.Ordinal))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
                _logSameBlob(_logger, GetSafeUri(blobA.Uri), null);
            return false;
        }

        try
        {
            Response<BlobProperties> blobAProperties = await blobA.GetPropertiesAsync(cancellationToken: cancellationToken)
                                                                 .NoSync();
            Response<BlobProperties> blobBProperties = await blobB.GetPropertiesAsync(cancellationToken: cancellationToken)
                                                                 .NoSync();
            byte[]? sourceHash = blobAProperties.Value.ContentHash;
            byte[]? targetHash = blobBProperties.Value.ContentHash;

            if (sourceHash is { Length: > 0 } && targetHash is { Length: > 0 } && sourceHash.AsSpan().SequenceEqual(targetHash))
            {
                _logger.LogInformation("Skipping copy because source and destination content hashes match");
                return false;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not compare source and destination properties; the copy will proceed");
        }

        return true;
    }

    private static string GetSafeUri(Uri uri) => uri.GetLeftPart(UriPartial.Path);
}
