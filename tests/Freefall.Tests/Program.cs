using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Freefall.Tests;

[AttributeUsage(AttributeTargets.Method)]
public sealed class FactAttribute : Attribute { }

public sealed class TestAssertionException : Exception
{
    public TestAssertionException(string message) : base(message) { }
}

public static class AssertEx
{
    public static void True(bool condition, string? message = null)
    {
        if (!condition) throw new TestAssertionException(message ?? "Expected true, got false.");
    }

    public static void False(bool condition, string? message = null)
    {
        if (condition) throw new TestAssertionException(message ?? "Expected false, got true.");
    }

    public static void Null(object? value, string? message = null)
    {
        if (value is not null) throw new TestAssertionException(message ?? $"Expected null, got {value}.");
    }

    public static T NotNull<T>(T? value, string? message = null) where T : class
    {
        if (value is null) throw new TestAssertionException(message ?? $"Expected non-null {typeof(T).Name}.");
        return value;
    }

    public static T NotNull<T>(T? value, string? message = null) where T : struct
    {
        if (!value.HasValue) throw new TestAssertionException(message ?? $"Expected non-null {typeof(T).Name}.");
        return value.Value;
    }

    public static void Equal<T>(T expected, T actual, string? message = null)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new TestAssertionException(message ?? $"Expected <{expected}>, got <{actual}>.");
    }

    public static void Contains(string expectedSubstring, string actual, StringComparison comparison = StringComparison.Ordinal)
    {
        if (!actual.Contains(expectedSubstring, comparison))
            throw new TestAssertionException($"Expected \"{actual}\" to contain \"{expectedSubstring}\".");
    }

    public static void DoesNotContain(string unexpectedSubstring, string actual, StringComparison comparison = StringComparison.Ordinal)
    {
        if (actual.Contains(unexpectedSubstring, comparison))
            throw new TestAssertionException($"Expected \"{actual}\" NOT to contain \"{unexpectedSubstring}\".");
    }

    public static TException Throws<TException>(Action action) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        throw new TestAssertionException($"Expected exception {typeof(TException).Name}, none thrown.");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }
        throw new TestAssertionException($"Expected exception {typeof(TException).Name}, none thrown.");
    }
}

internal static class TestTemp
{
    public static string CreateDir(string tag)
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"ft-{tag}-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(path);
        return path;
    }

    public static void DeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 3 && args[0] == "--child-target")
        {
            return RunChildTargetWindow(args[1], args[2]);
        }

        if (args is ["--groq-live"] or ["--codex-live"] or ["--agy-live"])
            return ProviderLiveCheck.Run(args[0]);
        string? filter = args.Length > 0 ? args[0] : null;
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        int exitCode = 1;

        app.Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                exitCode = await RunAllTestsAsync(filter);
            }
            finally
            {
                app.Shutdown(exitCode);
            }
        });

        app.Run();
        return exitCode;
    }

    private static async Task<int> RunAllTestsAsync(string? filter)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var methods = assembly.GetTypes()
            .Where(t => !t.IsAbstract && t.Namespace == "Freefall.Tests")
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(m => m.GetCustomAttribute<FactAttribute>() is not null)
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .Select(m => (Type: t, Method: m)))
            .ToList();

        if (!string.IsNullOrEmpty(filter))
        {
            methods = methods
                .Where(x => ($"{x.Type.Name}.{x.Method.Name}").Contains(filter, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        int passed = 0;
        int failed = 0;
        var totalSw = Stopwatch.StartNew();

        foreach (var (type, method) in methods)
        {
            string fullName = $"{type.Name}.{method.Name}";
            var sw = Stopwatch.StartNew();
            object? instance = null;
            try
            {
                instance = Activator.CreateInstance(type);
                object? res = method.Invoke(instance, null);
                if (res is Task t) await t;
                sw.Stop();
                passed++;
                Console.WriteLine($"[PASS] {fullName} ({sw.ElapsedMilliseconds} ms)");
            }
            catch (Exception raw)
            {
                sw.Stop();
                failed++;
                Exception ex = raw is TargetInvocationException tie && tie.InnerException is not null
                    ? tie.InnerException
                    : raw;
                Console.WriteLine($"[FAIL] {fullName}: {ex.Message}");
                Console.WriteLine(ex.StackTrace);
            }
            finally
            {
                if (instance is IDisposable d) d.Dispose();
            }
        }

        totalSw.Stop();
        Console.WriteLine();
        Console.WriteLine($"Freefall.Tests Summary: {passed} passed, {failed} failed ({totalSw.ElapsedMilliseconds} ms)");
        return failed == 0 ? 0 : 1;
    }

    private static int RunChildTargetWindow(string readyFile, string reportFile)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        int clickCount = 0;

        var win = new Window
        {
            Title = "Freefall Child Test Target",
            Width = 420,
            Height = 320,
            Left = 140,
            Top = 140,
            Topmost = true,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Background = new SolidColorBrush(Color.FromRgb(30, 30, 34))
        };

        var statusLabel = new TextBlock { Text = "Ready", Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8) };
        var btn = new Button { Content = "Action Trigger", Padding = new Thickness(12, 6, 12, 6), Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(btn, "Action Trigger");

        var cb = new CheckBox { Content = "Turbo Mode", Foreground = Brushes.White, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(cb, "Turbo Mode");

        var edit = new TextBox { Height = 28, Margin = new Thickness(0, 0, 0, 8) };
        AutomationProperties.SetName(edit, "Notes Input");

        var pwd = new PasswordBox { Height = 28, Margin = new Thickness(0, 0, 0, 8), Password = "super-secret-pin-99" };
        AutomationProperties.SetName(pwd, "Secret PIN");

        void WriteReport()
        {
            try
            {
                var info = new
                {
                    clicks = clickCount,
                    checkedState = cb.IsChecked == true,
                    editText = edit.Text,
                    passwordLength = pwd.Password.Length
                };
                File.WriteAllText(reportFile, JsonSerializer.Serialize(info));
            }
            catch { }
        }

        btn.Click += (_, _) =>
        {
            clickCount++;
            statusLabel.Text = $"Clicked {clickCount}";
            WriteReport();
        };
        cb.Checked += (_, _) => WriteReport();
        cb.Unchecked += (_, _) => WriteReport();
        edit.TextChanged += (_, _) => WriteReport();

        var stack = new StackPanel { Margin = new Thickness(16) };
        stack.Children.Add(statusLabel);
        stack.Children.Add(btn);
        stack.Children.Add(cb);
        stack.Children.Add(edit);
        stack.Children.Add(pwd);
        win.Content = stack;

        win.ContentRendered += (_, _) =>
        {
            edit.Focus();
            WriteReport();
            try
            {
                File.WriteAllText(readyFile, $"{Environment.ProcessId}");
            }
            catch { }
        };

        app.MainWindow = win;
        win.Show();
        win.Activate();
        return app.Run();
    }
}
