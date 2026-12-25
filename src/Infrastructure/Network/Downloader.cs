using System.Net;
using System.Runtime.CompilerServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using ChrManager.Application;
using ChrManager.Application.Contracts;
using ChrManager.Infrastructure.Persistence;
using Polly;
using Polly.Retry;

namespace ChrManager.Infrastructure.Network;

internal sealed class Downloader
{
	private readonly HttpClient _http;
	private readonly Action<long, long>? _sizeWarning;
	public Downloader (HttpClient http, Action<long, long>? sizeWarning = null)
	{
		_http = http;
		_sizeWarning = sizeWarning;
	}

	public async Task<string> DownloadAsync (Uri url, string target, string? expectedHash, long expectedSize, IProgress<DownloadProgress>? progress, CancellationToken token)
	{
		if (url.Scheme != Uri.UriSchemeHttps && !(url.IsLoopback && url.Scheme == Uri.UriSchemeHttp))
		{
			throw new AppFailure(FailureKind.DownloadRequiresHttps);
		}

		PortablePaths.RejectReparsePoints(target);
		if (File.Exists(target))
		{
			File.Delete(target);
		}

		_ = Directory.CreateDirectory(Path.GetDirectoryName(target)!);
		Transfer transfer = new(url, target, expectedHash, expectedSize, progress);
		return await transfer.CreatePipeline().ExecuteAsync(DownloadOnceAsync, transfer, token).ConfigureAwait(false);
	}

	private async ValueTask<string> DownloadOnceAsync (Transfer transfer, CancellationToken token)
	{
		(Uri url, string target, string? expectedHash, long expectedSize, IProgress<DownloadProgress>? progress) = transfer;
		string partial = target + ".part";
		PortablePaths.RejectReparsePoints(partial);
		try
		{
			using HttpResponseMessage response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
			_ = response.EnsureSuccessStatusCode();
			long? length = response.Content.Headers.ContentLength;
			long? total = length ?? (expectedSize > 0 ? expectedSize : null);
			Stream input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);

			await using ConfiguredAsyncDisposable inputLifetime = input.ConfigureAwait(false);
			using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			long count = 0;
			FileStream file = new(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.WriteThrough);
			await using (file.ConfigureAwait(false))
			{
				byte [] buffer = new byte [65536];
				int read;
				while ((read = await ReadNetworkAsync(input, buffer, token).ConfigureAwait(false)) != 0)
				{
					await file.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
					hash.AppendData(buffer, 0, read);
					count += read;
					progress?.Report(new(count, total));
				}

				await file.FlushAsync(token).ConfigureAwait(false);
			}

			if (length.HasValue && count != length)
			{
				throw new AppFailure(FailureKind.IncompleteDownload, length.Value, count);
			}

			if (expectedSize > 0 && count != expectedSize)
			{
				_sizeWarning?.Invoke(expectedSize, count);
			}

			string actual = Convert.ToHexStringLower(hash.GetHashAndReset());
			if (!string.IsNullOrWhiteSpace(expectedHash) && !actual.Equals(expectedHash.Trim(), StringComparison.OrdinalIgnoreCase))
			{
				throw new AppFailure(FailureKind.ChecksumMismatch);
			}

			File.Move(partial, target);
			progress?.Report(new(count, total, Complete: true));
			return actual;
		}
		finally
		{
			if (File.Exists(partial))
			{
				File.Delete(partial);
			}
		}
	}

	private static async ValueTask<int> ReadNetworkAsync (Stream input, Memory<byte> buffer, CancellationToken token)
	{
		try
		{
			return await input.ReadAsync(buffer, token).ConfigureAwait(false);
		}
		catch (IOException error)
		{
			throw new HttpRequestException(HttpRequestError.ResponseEnded, null, error);
		}
	}

	private sealed record Transfer (Uri Url, string Target, string? ExpectedHash, long ExpectedSize, IProgress<DownloadProgress>? Progress)
	{
		private const int MaxRetries = 3;

		public ResiliencePipeline CreatePipeline ()
		{
			return new ResiliencePipelineBuilder()
			.AddRetry(new RetryStrategyOptions
			{
				MaxRetryAttempts = MaxRetries,
				Delay = TimeSpan.FromSeconds(1),
				BackoffType = DelayBackoffType.Exponential,
				UseJitter = true,
				ShouldHandle = ShouldRetry,
				OnRetry = ReportRetry
			}).Build();
		}

		private static ValueTask<bool> ShouldRetry (RetryPredicateArguments<object> args)
		{
			Exception? error = args.Outcome.Exception;
			bool transient = error switch
			{
				HttpRequestException { StatusCode: { } status } => status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError,
				HttpRequestException request => IsTransientConnection(request),
				OperationCanceledException { InnerException: TimeoutException } => true,
				AppFailure { Kind: FailureKind.IncompleteDownload } => true,
				_ => false
			};
			return ValueTask.FromResult(transient && !args.Context.CancellationToken.IsCancellationRequested);
		}

		private static bool IsTransientConnection (HttpRequestException request)
		{
			for (Exception? cause = request; cause is not null; cause = cause.InnerException)
			{
				if (cause is AuthenticationException)
				{
					return false;
				}
			}

			return request.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError
				or HttpRequestError.ResponseEnded or HttpRequestError.HttpProtocolError
				|| request is { HttpRequestError: HttpRequestError.SecureConnectionError, InnerException: IOException };
		}

		private ValueTask ReportRetry (OnRetryArguments<object> args)
		{
			Progress?.Report(new(0, null, Retry: args.AttemptNumber + 1, MaxRetries: MaxRetries, Delay: args.RetryDelay));
			return ValueTask.CompletedTask;
		}
	}

	public static async Task<string> FileSha256Async (string path, CancellationToken token)
	{
		FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);

		await using ConfiguredAsyncDisposable streamLifetime = stream.ConfigureAwait(false);
		return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
	}
}
