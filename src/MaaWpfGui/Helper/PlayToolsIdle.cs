// <copyright file="PlayToolsIdle.cs" company="MaaAssistantArknights">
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
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaaWpfGui.Constants.Enums;
using MaaWpfGui.States;

namespace MaaWpfGui.Helper;

/// <summary>
/// 每轮任务最多发送一次归还通知。仅使用当前 Windows 会话中的本机管道。
/// </summary>
internal sealed class PlayToolsIdle
{
    private sealed class Round
    {
        private int _sent;

        internal bool TrySend() => Interlocked.Exchange(ref _sent, 1) == 0;
    }

    private Round? _round;

    internal void Changed(RunningState.RunningStateChangedEventArgs e, Func<object?> currentConnection)
    {
        var before = e.OldState;
        var after = e.NewState;
        if (!after.Idle && (before.Idle || before.Owner != after.Owner))
        {
            // 工具箱等也作废上一轮尚未送出的通知，但不参与通知。
            Volatile.Write(ref _round, after.Owner is RunOwner.TaskQueue or RunOwner.Copilot ? new Round() : null);
            return;
        }

        var stop = !before.Idle && !before.Stopping && after.Stopping;
        if (!stop && (before.Idle || !after.Idle))
        {
            return;
        }

        var round = Volatile.Read(ref _round);
        var connection = currentConnection();
        if (round == null || connection == null || !round.TrySend())
        {
            return;
        }

        var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        _ = Task.Run(async () => {
            using (deadline)
            {
                try
                {
                    bool Current() => !deadline.IsCancellationRequested &&
                        ReferenceEquals(round, Volatile.Read(ref _round)) && ReferenceEquals(connection, currentConnection());
                    if (!Current())
                    {
                        return;
                    }

                    using var process = Process.GetCurrentProcess();
                    using var pipe = new NamedPipeClientStream(".", $"ArkPC.MAA.Idle.v1.{process.SessionId}",
                        PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
                    await pipe.ConnectAsync(1000, deadline.Token).ConfigureAwait(false);

                    // 宿主先回一行只读代号。只回显两个数字，不解释其他指令。
                    var buffer = new byte[128];
                    int length = 0;
                    while (length < buffer.Length)
                    {
                        var read = await pipe.ReadAsync(buffer.AsMemory(length), deadline.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            return;
                        }

                        length += read;
                        if (buffer[length - 1] == '\n')
                        {
                            break;
                        }
                    }

                    if (buffer[length - 1] != '\n')
                    {
                        return;
                    }

                    using var challenge = JsonDocument.Parse(buffer.AsMemory(0, length));
                    var conn = challenge.RootElement.GetProperty("conn").GetUInt64();
                    var pause = challenge.RootElement.GetProperty("pause").GetUInt64();
                    var reply = JsonSerializer.SerializeToUtf8Bytes(new { kind = "maa_idle", reason = stop ? "stop" : "completed", conn, pause });
                    if (conn != 0 && Current())
                    {
                        await pipe.WriteAsync(reply, deadline.Token).ConfigureAwait(false);
                    }
                }
                catch (Exception)
                {
                    // 旧宿主、超时或断线：不干扰 MAA 自己的停止和收尾。
                }
            }
        });
    }
}
