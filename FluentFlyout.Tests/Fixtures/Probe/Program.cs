// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Text;
using System.Text.Json;
using FluentFlyout.Classes.Utils;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length == 1 && args[0] == "--interactive")
        {
            Console.WriteLine("READY");
            string? id;
            while ((id = Console.ReadLine()) != null)
                Console.WriteLine(JsonSerializer.Serialize(Detect(id)));
        }
        else
            Console.WriteLine(JsonSerializer.Serialize(args.Select(Detect).ToArray()));
    }

    private static object Detect(string id)
    {
        var (title, icon) = MediaPlayerData.GetAndCacheMediaPlayerData(id);
        var pid = MediaPlayerData.GetAndCacheProcessId(id);
        return new { Title = title, ProcessId = pid, HasIcon = icon != null };
    }
}
