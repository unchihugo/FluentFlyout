// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace FluentFlyout.Tests;

internal sealed class ShellRegistration : IDisposable
{
    private readonly string directory;

    public ShellRegistration()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
        if (string.IsNullOrWhiteSpace(programs))
            throw new InvalidOperationException("The current user's Start Menu is unavailable.");
        directory = Path.Combine(programs, "FluentFlyout.Tests." + Guid.NewGuid().ToString("N"));
    }

    public async Task RegisterAsync(string id, string name, string target, string? iconPath = null, string? arguments = null)
    {
        Directory.CreateDirectory(directory);
        string shortcut = Path.Combine(directory, name + ".lnk");
        await RunStaAsync(() =>
        {
            Type type = Type.GetTypeFromCLSID(new Guid("00021401-0000-0000-C000-000000000046"))
                ?? throw new InvalidOperationException("Windows Shell Link is unavailable.");
            var link = (IShellLink)Activator.CreateInstance(type)!;
            try
            {
                Marshal.ThrowExceptionForHR(link.SetPath(target));
                if (iconPath != null)
                    Marshal.ThrowExceptionForHR(link.SetIconLocation(iconPath, 0));
                if (arguments != null)
                    Marshal.ThrowExceptionForHR(link.SetArguments(arguments));
                var store = (IPropertyStore)link;
                var key = new PropertyKey(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);
                var value = new PropVariant { Type = 31, Pointer = Marshal.StringToCoTaskMemUni(id) };
                try
                {
                    Marshal.ThrowExceptionForHR(store.SetValue(ref key, ref value));
                    Marshal.ThrowExceptionForHR(store.Commit());
                }
                finally
                {
                    Marshal.ThrowExceptionForHR(PropVariantClear(ref value));
                }
                ((IPersistFile)link).Save(shortcut, true);
                if (arguments != null || iconPath != null)
                {
                    ((IPersistFile)link).Load(shortcut, 0);
                    var valueBuffer = new StringBuilder(32768);
                    if (arguments != null)
                    {
                        Marshal.ThrowExceptionForHR(link.GetArguments(valueBuffer, valueBuffer.Capacity));
                        if (!string.Equals(valueBuffer.ToString(), arguments, StringComparison.Ordinal))
                            throw new InvalidOperationException($"Shortcut arguments were not saved: '{shortcut}'.");
                    }
                    if (iconPath != null)
                    {
                        valueBuffer.Clear();
                        Marshal.ThrowExceptionForHR(link.GetIconLocation(valueBuffer, valueBuffer.Capacity, out int iconIndex));
                        if (iconIndex != 0 || !string.Equals(valueBuffer.ToString(), iconPath, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"Shortcut icon was not saved: '{shortcut}'.");
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(link);
            }

            Type shellType = Type.GetTypeFromProgID("Shell.Application")
                ?? throw new InvalidOperationException("Windows Shell is unavailable.");
            dynamic application = Activator.CreateInstance(shellType)!;
            var until = DateTime.UtcNow.AddSeconds(30);
            while (DateTime.UtcNow < until)
            {
                object? itemObject = application.NameSpace("shell:AppsFolder")?.ParseName(id);
                if (itemObject != null)
                {
                    dynamic item = itemObject;
                    string? foundName = item.Name;
                    string? foundTarget = item.ExtendedProperty("System.Link.TargetParsingPath") as string;
                    if (string.Equals(foundName, name, StringComparison.Ordinal)
                        && string.Equals(foundTarget, target, StringComparison.OrdinalIgnoreCase))
                        return;
                }
                Thread.Sleep(250);
            }
            throw new TimeoutException($"Shell did not index fixture shortcut '{shortcut}' with id '{id}' and target '{target}'.");
        });
    }

    public void Dispose()
    {
        if (!Directory.Exists(directory)) return;
        foreach (string file in Directory.EnumerateFiles(directory, "*.lnk")) File.Delete(file);
        Directory.Delete(directory);
    }

    private static Task RunStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant variant);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid format, uint id)
    {
        public readonly Guid Format = format;
        public readonly uint Id = id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        private ushort reserved1;
        private ushort reserved2;
        private ushort reserved3;
        public IntPtr Pointer;
        private IntPtr unionPadding;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        [PreserveSig] int GetPath(IntPtr path, int size, IntPtr data, uint flags);
        [PreserveSig] int GetIDList(out IntPtr list);
        [PreserveSig] int SetIDList(IntPtr list);
        [PreserveSig] int GetDescription(IntPtr name, int size);
        [PreserveSig] int SetDescription(IntPtr name);
        [PreserveSig] int GetWorkingDirectory(IntPtr path, int size);
        [PreserveSig] int SetWorkingDirectory(IntPtr path);
        [PreserveSig] int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int size);
        [PreserveSig] int SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        [PreserveSig] int GetHotkey(out short hotkey);
        [PreserveSig] int SetHotkey(short hotkey);
        [PreserveSig] int GetShowCmd(out int showCommand);
        [PreserveSig] int SetShowCmd(int showCommand);
        [PreserveSig] int GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int size, out int index);
        [PreserveSig] int SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        [PreserveSig] int SetRelativePath(IntPtr path, uint reserved);
        [PreserveSig] int Resolve(IntPtr window, uint flags);
        [PreserveSig] int SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }
}
