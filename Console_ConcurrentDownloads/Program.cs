using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

class Program
{
    private static readonly HttpClient _httpClient;

    static Program()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(60)
        };

        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) " +
            "AppleWebKit/537.36 (KHTML, like Gecko) " +
            "Chrome/120.0.0.0 Safari/537.36");

        _httpClient.DefaultRequestHeaders.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/webp,*/*;q=0.8");
    }

    static async Task Main(string[] args)
    {
        var urls = new List<string>
        {
            "https://www.w3.org/WAI/ER/tests/xhtml/testfiles/resources/pdf/dummy.pdf",
            "https://jsonplaceholder.typicode.com/todos/1",
            "https://upload.wikimedia.org/wikipedia/commons/3/3f/JPEG_example_flower.jpg"
        };

        var outputDir = Path.Combine(Directory.GetCurrentDirectory(), "downloads");
        Directory.CreateDirectory(outputDir);

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => {
            e.Cancel = true;
            cts.Cancel();
            Console.WriteLine("Cancellation requested...");
        };

        Console.WriteLine($"Starting download of {urls.Count} files...");

        var stopwatch = Stopwatch.StartNew();

        int maxConcurrent = 4;
        var semaphore = new SemaphoreSlim(maxConcurrent);

        var downloadTasks = new List<Task>();
        foreach (var url in urls)
            downloadTasks.Add(DownloadAndSaveAsync(url, outputDir, semaphore, cts.Token));

        try
        {
            await Task.WhenAll(downloadTasks);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Downloads cancelled.");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Unexpected error: {ex.Message}");
        }
        finally
        {
            stopwatch.Stop();
            Console.WriteLine($"Total time: {stopwatch.Elapsed.TotalSeconds:F2} seconds");
            semaphore.Dispose();
        }
    }

    private static async Task DownloadAndSaveAsync(string url, string outputDir, SemaphoreSlim semaphore, CancellationToken ct)
    {
        await semaphore.WaitAsync(ct);
        try
        {
            const int maxRetries = 2;
            for (int attempt = 1; attempt <= maxRetries + 1; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);

                    if (url.Contains("upload.wikimedia.org") || url.Contains("commons.wikimedia.org"))
                    {
                        request.Headers.Referrer = new Uri("https://commons.wikimedia.org/");
                    }

                    using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

                    if (response.StatusCode == HttpStatusCode.Forbidden)
                    {
                        Console.WriteLine($"Server returned 403 for {url}. Try adding a different User-Agent/Referer or open in browser to confirm accessibility.");
                    }

                    response.EnsureSuccessStatusCode();

                    var fileName = await DetermineFileNameAsync(response, url);
                    var filePath = Path.Combine(outputDir, fileName);

                    await using (var responseStream = await response.Content.ReadAsStreamAsync(ct))
                    await using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        await responseStream.CopyToAsync(fs, ct);
                    }

                    Console.WriteLine($"Downloaded: {url} -> {fileName}");
                    break;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    Console.WriteLine($"Cancelled: {url}");
                    throw;
                }
                catch (HttpRequestException ex) when (attempt <= maxRetries)
                {
                    Console.WriteLine($"Error downloading {url} (attempt {attempt}): {ex.Message}. Retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(1 * attempt), ct);
                }
                catch (Exception ex) when (attempt <= maxRetries)
                {
                    Console.WriteLine($"Error downloading {url} (attempt {attempt}): {ex.Message}. Retrying...");
                    await Task.Delay(TimeSpan.FromSeconds(1 * attempt), ct);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Failed to download {url}: {ex.Message}");
                    throw;
                }
            }
        }
        finally
        {
            semaphore.Release();
        }
    }

    private static async Task<string> DetermineFileNameAsync(HttpResponseMessage response, string url)
    {
        if (response.Content?.Headers?.ContentDisposition?.FileNameStar != null)
            return SanitizeFileName(response.Content.Headers.ContentDisposition.FileNameStar);
        if (response.Content?.Headers?.ContentDisposition?.FileName != null)
            return SanitizeFileName(response.Content.Headers.ContentDisposition.FileName.Trim('"'));

        try
        {
            var uri = new Uri(url);
            var name = Path.GetFileName(uri.LocalPath);
            if (!string.IsNullOrWhiteSpace(name))
                return SanitizeFileName(name);
        }
        catch {  }

        var contentType = response.Content?.Headers?.ContentType?.MediaType ?? "";
        var ext = MapContentTypeToExtension(contentType);

        var hash = Math.Abs(url.GetHashCode());
        return $"file_{hash}{ext}";
    }

    private static string SanitizeFileName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        if (name.Length > 200) name = name.Substring(name.Length - 200);
        return name;
    }

    private static string MapContentTypeToExtension(string contentType)
    {
        return contentType switch
        {
            "image/jpeg" => ".jpg",
            "image/png" => ".png",
            "image/gif" => ".gif",
            "application/pdf" => ".pdf",
            "application/json" => ".json",
            "text/html" => ".html",
            "text/plain" => ".txt",
            _ => ".dat"
        };
    }
}
