// <copyright file="PrtsEdition.cs" company="MaaAssistantArknights">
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
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace MaaWpfGui.Helper;

/// <summary>
/// 连接版只提示有新版本，不使用上游的软件更新通道。资源更新仍由 ResourceUpdater 处理。
/// </summary>
public static class PrtsEdition
{
    public const string Title = "MAA（PRTS-PC 连接版，非官方）";
    private const string TagPrefix = "prts-pc-v";
    private const string Latest = "https://api.github.com/repos/zsl040720/Maa/releases/latest";

    public static bool AppUpdatesEnabled => false;

    internal static Version CurrentVersion { get; } = Version.Parse(typeof(PrtsEdition).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "PrtsEditionVersion").Value!);

    internal sealed record Release(Version Version, bool ReturnToOfficial)
    {
        public string Url => $"https://github.com/zsl040720/Maa/releases/tag/{TagPrefix}{Version}";
    }

    internal static async Task<Release?> CheckAsync(HttpMessageHandler? handler = null)
    {
        try
        {
            // 独立匿名请求，不带资源更新凭据，不跟随重定向或采用响应提供的链接。
            using var client = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            {
                Timeout = TimeSpan.FromSeconds(4),
                MaxResponseContentBufferSize = 512 * 1024,
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("MAA-PRTS-PC/" + CurrentVersion);
            var json = await client.GetStringAsync(Latest).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var tag = root.GetProperty("tag_name").GetString();
            if (tag == null || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)
                || !Version.TryParse(tag.AsSpan(TagPrefix.Length), out var next)
                || next.Build < 0 || next.Revision >= 0 || tag != TagPrefix + next || next <= CurrentVersion)
            {
                return null;
            }

            static bool Retiring(JsonElement data, string key) =>
                data.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
                && field.GetString()!.Contains("请改用官方 MAA", StringComparison.Ordinal);

            return new Release(next, Retiring(root, "name") || Retiring(root, "body"));
        }
        catch (Exception)
        {
            // 版本提示失败不干扰启动，也不重试。
            return null;
        }
    }
}
