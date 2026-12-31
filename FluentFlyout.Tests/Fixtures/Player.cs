// Copyright (c) 2024-2026 The FluentFlyout Authors
// SPDX-License-Identifier: GPL-3.0-or-later

using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

internal static class Player
{
    private const int ExtendedStyle = -20;
    private const int ToolWindow = 0x80;
    private const int AppWindow = 0x40000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr window, int index, int value);

    [DllImport("advapi32.dll", EntryPoint = "ConvertStringSecurityDescriptorToSecurityDescriptorW", SetLastError = true)]
    private static extern bool ConvertSecurityDescriptor(
        [MarshalAs(UnmanagedType.LPWStr)] string sddl, uint revision, out IntPtr descriptor, out uint size);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetKernelObjectSecurity(IntPtr handle, uint securityInformation, IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [STAThread]
    private static void Main(string[] args)
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        if (args.Contains("--window"))
        {
            var window = new Window
            {
                Title = "FluentFlyout test fixture",
                Width = 1,
                Height = 1,
                Left = -32000,
                Top = -32000,
                WindowStyle = WindowStyle.None,
                ShowInTaskbar = true,
                ShowActivated = false
            };
            window.SourceInitialized += (_, _) =>
            {
                IntPtr handle = new WindowInteropHelper(window).Handle;
                Marshal.SetLastPInvokeError(0);
                int style = GetWindowLong(handle, ExtendedStyle);
                int error = Marshal.GetLastPInvokeError();
                if (style == 0 && error != 0) throw new Win32Exception(error);
                Marshal.SetLastPInvokeError(0);
                int previous = SetWindowLong(handle, ExtendedStyle, (style | ToolWindow) & ~AppWindow);
                error = Marshal.GetLastPInvokeError();
                if (previous == 0 && error != 0) throw new Win32Exception(error);
            };
            window.Show();
        }

        if (args.Contains("--deny-inspection"))
        {
            const string descriptor = "D:(D;;0x00000410;;;WD)(A;;GA;;;OW)(A;;GA;;;SY)(A;;GA;;;BA)";
            if (!ConvertSecurityDescriptor(descriptor, 1, out IntPtr securityDescriptor, out _))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                if (!SetKernelObjectSecurity(GetCurrentProcess(), 4, securityDescriptor))
                    throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            finally
            {
                LocalFree(securityDescriptor);
            }
        }

        var timeout = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        timeout.Tick += (_, _) => application.Shutdown();
        timeout.Start();
        _ = Task.Run(() =>
        {
            Console.ReadLine();
            application.Dispatcher.InvokeShutdown();
        });
        Console.WriteLine("READY");
        application.Run();
    }
}
