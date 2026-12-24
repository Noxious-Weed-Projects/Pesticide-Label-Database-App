namespace PesticideLabels.Core;

/// <summary>
/// Reads a JSON answer from EPA or CDMS within a size limit and a time limit. HttpClient's own
/// timeout ends once the headers have arrived, so a body that never ends or never arrives would
/// otherwise be read for ever.
/// </summary>
internal static class BoundedAnswer
{
    /// <summary>
    /// The whole answer, headers and body, as a stream to read the JSON from. It has to arrive
    /// within the client's timeout and be no larger than <paramref name="maxBytes"/>.
    /// </summary>
    /// <exception cref="TaskCanceledException">The answer did not arrive in time.</exception>
    /// <exception cref="IOException">The answer is larger than <paramref name="maxBytes"/>.</exception>
    public static async Task<MemoryStream> ReadAsync(
        HttpClient http, Uri uri, int maxBytes, string tookTooLong, string tooLarge, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(http.Timeout);
        var answer = new MemoryStream();
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            int read;
            // One byte more than is accepted is read, to tell an answer of exactly the limit from a longer one.
            while (answer.Length <= maxBytes
                   && (read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, maxBytes + 1 - answer.Length)), deadline.Token).ConfigureAwait(false)) > 0)
            {
                answer.Write(buffer, 0, read);
            }
        }
        catch (OperationCanceledException ex) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // Reported the way HttpClient reports its own timeout, which callers already treat as a failed request.
            throw new TaskCanceledException(tookTooLong, new TimeoutException(ex.Message, ex));
        }
        if (answer.Length > maxBytes)
            throw new IOException(tooLarge);

        answer.Position = 0;
        return answer;
    }
}
