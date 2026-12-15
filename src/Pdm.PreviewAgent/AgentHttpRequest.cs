using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Upton.Pdm.PreviewAgent;

/// <summary>
/// 极简HTTP/1.1 请求解析与响应写入：提供健康检查、转换与已认证的结果取回，
/// 不依赖 http.sys，因此不需要管理员预留URL，也不需要额外组件。
/// </summary>
internal sealed class AgentHttpRequest
{
    private readonly Dictionary<string, string> headers;

    private AgentHttpRequest(string method, string path, Dictionary<string, string> headers, Stream body, long contentLength)
    {
        this.headers = headers;
        Method = method;
        Path = path;
        Body = body;
        ContentLength = contentLength;
    }

    public string Method { get; }

    public string Path { get; }

    public Stream Body { get; }

    public long ContentLength { get; }

    public string Header(string name) => headers.TryGetValue(name, out var value) ? value : null;

    public static async Task<AgentHttpRequest> ReadAsync(Stream stream)
    {
        var requestLine = await ReadLineAsync(stream);
        if (string.IsNullOrWhiteSpace(requestLine)) return null;
        var parts = requestLine.Split(' ');
        if (parts.Length < 2) throw new InvalidDataException($"无法解析HTTP请求行：{requestLine}");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var lines = 0; ; lines++)
        {
            if (lines > 100) throw new InvalidDataException("请求头数量超过限制。");
            var line = await ReadLineAsync(stream);
            if (string.IsNullOrEmpty(line)) break;
            var separator = line.IndexOf(':');
            if (separator <= 0) continue;
            headers[line.Substring(0, separator).Trim()] = line.Substring(separator + 1).Trim();
        }
        var contentLength = 0L;
        var lengthText = headers.TryGetValue("Content-Length", out var value) ? value : null;
        if (!string.IsNullOrWhiteSpace(lengthText) && !long.TryParse(lengthText, out contentLength))
            throw new InvalidDataException("Content-Length 无效。");
        return new AgentHttpRequest(parts[0], parts[1], headers, stream, Math.Max(0, contentLength));
    }

    public async Task CopyBodyToAsync(Stream target, long maxBytes, int idleSeconds = 120)
    {
        if (ContentLength <= 0) throw new InvalidDataException("转换请求没有内容。");
        if (ContentLength > maxBytes) throw new InvalidDataException($"转换请求过大（{ContentLength} 字节），超过上限 {maxBytes} 字节。");
        using var timer = IdleTimer(Body);
        var remaining = ContentLength;
        var buffer = new byte[81920];
        while (remaining > 0)
        {
            timer.Change(IdleMs(idleSeconds), -1);
            var read = await Body.ReadAsync(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read <= 0) throw new InvalidDataException("转换请求内容不完整。");
            await target.WriteAsync(buffer, 0, read);
            remaining -= read;
        }
    }

    private static int IdleMs(int seconds) => Math.Max(5, Math.Min(600, seconds)) * 1000;
    private static System.Threading.Timer IdleTimer(Stream stream) => new System.Threading.Timer(_ =>
    {
        try { stream.Dispose(); } catch (IOException) { }
    }, null, -1, -1);

    public static async Task WriteResponseAsync(Stream stream, int statusCode, string contentType, long contentLength, Stream body, int idleSeconds = 120)
    {
        var header = new StringBuilder()
            .Append("HTTP/1.1 ").Append(statusCode).Append(' ').Append(StatusText(statusCode)).Append("\r\n")
            .Append("Content-Type: ").Append(contentType).Append("\r\n")
            .Append("Content-Length: ").Append(contentLength).Append("\r\n")
            .Append("Connection: close\r\n\r\n")
            .ToString();
        var headerBytes = Encoding.ASCII.GetBytes(header);
        using var timer = IdleTimer(stream);
        timer.Change(IdleMs(idleSeconds), -1);
        await stream.WriteAsync(headerBytes, 0, headerBytes.Length);
        var buffer = new byte[(int)Math.Min(81920, Math.Max(1, contentLength))];
        int read;
        while ((read = await body.ReadAsync(buffer, 0, buffer.Length)) > 0)
        {
            timer.Change(IdleMs(idleSeconds), -1);
            await stream.WriteAsync(buffer, 0, read);
        }
        await stream.FlushAsync();
    }

    private static string StatusText(int statusCode) => statusCode switch
    {
        200 => "OK",
        401 => "Unauthorized",
        404 => "Not Found",
        405 => "Method Not Allowed",
        503 => "Service Unavailable",
        _ => "Internal Server Error"
    };

    private static async Task<string> ReadLineAsync(Stream stream)
    {
        var buffer = new List<byte>(128);
        while (true)
        {
            var value = stream.ReadByte();
            if (value < 0) return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            if (value == '\n')
            {
                if (buffer.Count > 0 && buffer[buffer.Count - 1] == '\r') buffer.RemoveAt(buffer.Count - 1);
                return Encoding.UTF8.GetString(buffer.ToArray());
            }
            buffer.Add((byte)value);
            if (buffer.Count > 8192) throw new InvalidDataException("HTTP请求头过大。");
        }
    }
}
