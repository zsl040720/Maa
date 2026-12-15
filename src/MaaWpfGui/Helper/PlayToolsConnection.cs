// <copyright file="PlayToolsConnection.cs" company="MaaAssistantArknights">
// Part of the MaaWpfGui project, maintained by the MaaAssistantArknights team (Maa Team)
// Copyright (C) 2021-2026 MaaAssistantArknights Contributors
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License v3.0 only as published by
// the Free Software Foundation, either version 3 of the License, or
// any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY
// </copyright>

#nullable enable

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace MaaWpfGui.Helper;

/// <summary>
/// 每次 PlayTools 握手独占一条结束管道。Core 断线与管道通知可能乱序，两者共享同一次停止结果。
/// </summary>
internal sealed class PlayToolsConnection
{
    private readonly Lock _gate = new();
    private readonly Lazy<Task<bool>> _result;
    private CancellationTokenSource? _listener;
    private long _round;

    internal PlayToolsConnection(Func<PlayToolsConnection, CancellationToken, Task<bool>> stop)
    {
        _result = new(() => StopAsync(stop));
    }

    internal long Round => Volatile.Read(ref _round);

    // 测试连接时没有任务，可供首轮使用；此后不允许旧连接接管下一轮。
    internal void BindRound(long round) => Interlocked.CompareExchange(ref _round, round, 0);

    internal void Listen(string address)
    {
        if (!IPEndPoint.TryParse(address, out var endpoint) || !endpoint.Address.Equals(IPAddress.Loopback) || endpoint.Port == 0)
        {
            return;
        }

        lock (_gate)
        {
            var listener = _listener = new CancellationTokenSource();
            _ = Task.Run(() => ListenAsync(endpoint.Port, listener));
        }
    }

    internal void Cancel()
    {
        lock (_gate)
        {
            _listener?.Cancel();
        }
    }

    internal Task<bool> EndAsync() => _result.Value;

    private async Task<bool> StopAsync(Func<PlayToolsConnection, CancellationToken, Task<bool>> stop)
    {
        lock (_gate)
        {
            // TCP 先断时保留管道，等宿主发来 stop 后仍能答复。
            _listener?.CancelAfter(TimeSpan.FromSeconds(8));
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        try
        {
            return await stop(this, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task ListenAsync(int port, CancellationTokenSource listener)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            using var pipe = new NamedPipeClientStream(".", $"ArkPC.MAA.End.v1.{process.SessionId}",
                PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
            ulong conn;
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(listener.Token))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(3));
                await pipe.ConnectAsync(3000, handshake.Token).ConfigureAwait(false);
                using var hello = await ReadAsync(pipe, handshake.Token).ConfigureAwait(false);
                var root = hello.RootElement;
                conn = root.GetProperty("conn").GetUInt64();
                var peer = root.GetProperty("peer_port").GetUInt16();
                if (root.GetPropertyCount() != 3 || conn == 0 || peer == 0 || root.GetProperty("server_port").GetUInt16() != port ||
                    !IsPeer(pipe.SafePipeHandle, peer, (ushort)port))
                {
                    return;
                }

                await ReplyAsync(pipe, "ready", conn, handshake.Token).ConfigureAwait(false);
            }

            using var request = await ReadAsync(pipe, listener.Token).ConfigureAwait(false);
            var command = request.RootElement;
            if (command.GetPropertyCount() == 2 && command.GetProperty("kind").GetString() == "stop" &&
                command.GetProperty("conn").GetUInt64() == conn)
            {
                var stopped = await EndAsync().ConfigureAwait(false);
                await ReplyAsync(pipe, stopped ? "stopped" : "failed", conn, listener.Token).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 旧宿主没有此管道；管道不可用、取消或协议不匹配时仍由 Core 断线回调收尾。
        }
        finally
        {
            lock (_gate)
            {
                _listener = null;
                listener.Dispose();
            }
        }
    }

    private static ValueTask ReplyAsync(Stream pipe, string kind, ulong conn, CancellationToken token) =>
        pipe.WriteAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { kind, conn }) + "\n"), token);

    private static async Task<JsonDocument> ReadAsync(Stream pipe, CancellationToken token)
    {
        var buffer = new byte[256];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await pipe.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            length += read;
            if (buffer[length - 1] == '\n')
            {
                return JsonDocument.Parse(buffer.AsMemory(0, length), new JsonDocumentOptions { AllowDuplicateProperties = false });
            }
        }

        throw new InvalidDataException();
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern uint GetExtendedTcpTable([Out] byte[]? table, ref int size, bool sort, int family, int tableClass, int reserved);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct TcpRow(uint State, uint LocalAddress, uint LocalPort, uint RemoteAddress, uint RemotePort, uint Pid);

    private static bool IsPeer(SafePipeHandle pipe, ushort peer, ushort server)
    {
        if (!GetNamedPipeServerProcessId(pipe, out var pid) || pid == 0)
        {
            return false;
        }

        // AF_INET / TCP_TABLE_OWNER_PID_CONNECTIONS。只在握手时核对双向连接；收到 stop 时 TCP 可能已经关闭。
        const uint Loopback = 0x0100007f;
        const uint Established = 5;
        byte[]? table = null;
        int size = 0;
        for (int attempt = 0; attempt < 3; ++attempt)
        {
            var status = GetExtendedTcpTable(table, ref size, false, 2, 4, 0);
            if (status == 122)
            {
                table = new byte[size];
                continue;
            }

            if (status != 0 || table == null)
            {
                return false;
            }

            var rows = MemoryMarshal.Cast<byte, TcpRow>(table.AsSpan(sizeof(int)))[..BitConverter.ToInt32(table)];
            bool clientFound = false;
            bool serverFound = false;
            foreach (var row in rows)
            {
                if (row.State != Established || row.LocalAddress != Loopback || row.RemoteAddress != Loopback)
                {
                    continue;
                }

                var local = BinaryPrimitives.ReverseEndianness((ushort)row.LocalPort);
                var remote = BinaryPrimitives.ReverseEndianness((ushort)row.RemotePort);
                clientFound |= row.Pid == Environment.ProcessId && local == peer && remote == server;
                serverFound |= row.Pid == pid && local == server && remote == peer;
            }

            return clientFound && serverFound;
        }

        return false;
    }
}
