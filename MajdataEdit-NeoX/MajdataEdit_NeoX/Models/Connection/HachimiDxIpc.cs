using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MajdataEdit_NeoX.Models.Connection;

/// <summary>
/// HachimiDX 的外部控制通道：监听 8015 收 load/exit（JSON v1 + seq + ack），
/// 向 8014 广播 play/pause/seek。端口与字段必须和 HachimiDX 的
/// <c>majdata_command_client.py</c> / <c>majdata_sync_server.py</c> 保持一致。
/// </summary>
internal sealed class HachimiDxIpc : IDisposable
{
    public const int EditListenPort = 8015;
    public const int HachimiListenPort = 8014;

    public sealed class LoadCommandEventArgs : EventArgs
    {
        public required string Folder { get; init; }
        public required string Maidata { get; init; }
        public required string Track { get; init; }
        public string? Pv { get; init; }
    }

    public event EventHandler<LoadCommandEventArgs>? LoadRequested;
    public event EventHandler? ExitRequested;

    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _seqLock = new();
    private long _lastSeq = -1;
    private UdpClient? _listener;
    private UdpClient? _sender;
    private Task? _receiveLoop;

    /// <summary>开始监听。端口被占用等失败由调用方处理。</summary>
    public void Start()
    {
        if (_listener is not null) return;

        UdpClient? listener = null;
        UdpClient? sender = null;
        try
        {
            listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, EditListenPort));
            sender = new UdpClient(AddressFamily.InterNetwork);
            _listener = listener;
            _sender = sender;
            _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        }
        catch
        {
            _listener = null;
            _sender = null;
            listener?.Dispose();
            sender?.Dispose();
            throw;
        }
    }

    public void SendEvent(JsonObject payload)
    {
        payload["v"] = 1;
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        try
        {
            _sender?.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, HachimiListenPort));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HachimiDX] send event failed: {ex.Message}");
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _listener!.ReceiveAsync(ct);
                HandleDatagram(result.Buffer, result.RemoteEndPoint);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HachimiDX] receive failed: {ex.Message}");
            }
        }
    }

    private void HandleDatagram(byte[] buffer, IPEndPoint remote)
    {
        JsonObject? msg;
        try
        {
            msg = JsonNode.Parse(Encoding.UTF8.GetString(buffer)) as JsonObject;
        }
        catch
        {
            return;
        }
        if (msg is null) return;

        var type = GetString(msg, "type");
        var seq = GetLong(msg, "seq") ?? -1;

        if (seq >= 0)
        {
            lock (_seqLock)
            {
                if (seq <= _lastSeq)
                {
                    SendAck(remote, seq, "ok");
                    return;
                }
                _lastSeq = seq;
            }
        }

        switch (type)
        {
            case "load":
            {
                var folder = GetString(msg, "folder");
                var maidata = GetString(msg, "maidata");
                var track = GetString(msg, "track");
                var pv = GetString(msg, "pv");
                if (string.IsNullOrWhiteSpace(folder) ||
                    string.IsNullOrWhiteSpace(maidata) ||
                    string.IsNullOrWhiteSpace(track))
                {
                    SendAck(remote, seq, "error", "missing folder/maidata/track");
                    return;
                }

                try
                {
                    LoadRequested?.Invoke(this, new LoadCommandEventArgs
                    {
                        Folder = folder,
                        Maidata = maidata,
                        Track = track,
                        Pv = string.IsNullOrWhiteSpace(pv) ? null : pv,
                    });
                }
                catch (Exception ex)
                {
                    // 处理器异常不能吃掉 ack，否则 HachimiDX 会重发同一条指令。
                    Debug.WriteLine($"[HachimiDX] load handler failed: {ex.Message}");
                }
                SendAck(remote, seq, "ok");
                break;
            }
            case "exit":
                try
                {
                    ExitRequested?.Invoke(this, EventArgs.Empty);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[HachimiDX] exit handler failed: {ex.Message}");
                }
                SendAck(remote, seq, "ok");
                break;
            default:
                SendAck(remote, seq, "error", $"unknown type: {type}");
                break;
        }
    }

    private void SendAck(IPEndPoint remote, long seq, string status, string? error = null)
    {
        var ack = new JsonObject
        {
            ["v"] = 1,
            ["type"] = "ack",
            ["seq"] = seq,
            ["status"] = status,
        };
        if (error is not null)
            ack["error"] = error;

        var bytes = Encoding.UTF8.GetBytes(ack.ToJsonString());
        try
        {
            _listener?.Send(bytes, bytes.Length, remote);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HachimiDX] ack failed: {ex.Message}");
        }
    }

    private static string? GetString(JsonObject msg, string name)
        => msg[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static long? GetLong(JsonObject msg, string name)
        => msg[name] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;

    public void Dispose()
    {
        _cts.Cancel();
        _listener?.Dispose();
        _sender?.Dispose();
        _cts.Dispose();
    }
}
