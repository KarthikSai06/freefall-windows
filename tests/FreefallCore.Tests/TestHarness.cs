using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

namespace FreefallCore.Tests;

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
        {
            throw new TestAssertionException(message ?? $"Expected <{expected}>, got <{actual}>.");
        }
    }

    public static void NotEqual<T>(T unexpected, T actual, string? message = null)
    {
        if (EqualityComparer<T>.Default.Equals(unexpected, actual))
        {
            throw new TestAssertionException(message ?? $"Did not expect <{unexpected}>.");
        }
    }

    public static void ApproxEqual(double expected, double actual, double tolerance = 1e-6, string? message = null)
    {
        if (double.IsNaN(actual) || Math.Abs(expected - actual) > tolerance)
        {
            throw new TestAssertionException(message ?? $"Expected {expected} ± {tolerance}, got {actual}.");
        }
    }

    public static void Contains(string expectedSubstring, string actual, StringComparison comparison = StringComparison.Ordinal)
    {
        if (!actual.Contains(expectedSubstring, comparison))
        {
            throw new TestAssertionException($"Expected \"{actual}\" to contain \"{expectedSubstring}\".");
        }
    }

    public static void DoesNotContain(string unexpectedSubstring, string actual, StringComparison comparison = StringComparison.Ordinal)
    {
        if (actual.Contains(unexpectedSubstring, comparison))
        {
            throw new TestAssertionException($"Expected \"{actual}\" NOT to contain \"{unexpectedSubstring}\".");
        }
    }

    public static void SequenceEqual<T>(IEnumerable<T> expected, IEnumerable<T> actual, string? message = null)
    {
        var e = expected.ToList();
        var a = actual.ToList();
        if (!e.SequenceEqual(a))
        {
            throw new TestAssertionException(message ??
                $"Sequences differ.\nExpected ({e.Count}): [{string.Join(", ", e)}]\nActual   ({a.Count}): [{string.Join(", ", a)}]");
        }
    }

    public static TException Throws<TException>(Action action, string? message = null) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new TestAssertionException(message ?? $"Expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new TestAssertionException(message ?? $"Expected {typeof(TException).Name}, no exception thrown.");
    }

    public static async Task<TException> ThrowsAsync<TException>(Func<Task> action, string? message = null) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException ex)
        {
            return ex;
        }
        catch (Exception ex)
        {
            throw new TestAssertionException(message ?? $"Expected {typeof(TException).Name}, got {ex.GetType().Name}: {ex.Message}");
        }
        throw new TestAssertionException(message ?? $"Expected {typeof(TException).Name}, no exception thrown.");
    }

    public static void Fail(string message) => throw new TestAssertionException(message);
}

/// <summary>
/// Single-threaded SynchronizationContext so @MainActor tests and async continuations run deterministically.
/// </summary>
public sealed class SingleThreadSyncContext : SynchronizationContext, IDisposable
{
    private readonly System.Collections.Concurrent.BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();
    private readonly int _threadId = Environment.CurrentManagedThreadId;

    public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

    public override void Send(SendOrPostCallback d, object? state)
    {
        if (Environment.CurrentManagedThreadId == _threadId)
        {
            d(state);
            return;
        }
        using var done = new System.Threading.ManualResetEventSlim(false);
        Exception? error = null;
        _queue.Add((_ =>
        {
            try { d(state); }
            catch (Exception ex) { error = ex; }
            finally { done.Set(); }
        }, null));
        done.Wait();
        if (error is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(error);
    }

    public void DrainPending()
    {
        while (_queue.TryTake(out var item))
        {
            item.Callback(item.State);
        }
    }

    public Task RunAsync(Func<Task> body)
    {
        var prev = Current;
        SetSynchronizationContext(this);
        try
        {
            var task = body();
            while (!task.IsCompleted)
            {
                DrainPending();
                if (!task.IsCompleted && _queue.TryTake(out var item, 5))
                {
                    item.Callback(item.State);
                }
            }
            DrainPending();
            return task;
        }
        finally
        {
            SetSynchronizationContext(prev);
        }
    }

    public void Dispose() => _queue.Dispose();
}

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        string? filter = null;
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--filter")
            {
                filter = args[i + 1];
                break;
            }
        }

        var testTypes = Assembly.GetExecutingAssembly()
            .GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Any(m => m.GetCustomAttribute<FactAttribute>() is not null))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

        int passed = 0;
        int failed = 0;
        var swTotal = Stopwatch.StartNew();

        foreach (var type in testTypes)
        {
            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .Where(m => m.GetCustomAttribute<FactAttribute>() is not null)
                .OrderBy(m => m.Name, StringComparer.Ordinal)
                .ToList();

            foreach (var method in methods)
            {
                string fullName = $"{type.Name}.{method.Name}";
                if (filter is not null && !fullName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                    continue;

                var sw = Stopwatch.StartNew();
                try
                {
                    object instance = Activator.CreateInstance(type)!;
                    try
                    {
                        using var syncCtx = new SingleThreadSyncContext();
                        await syncCtx.RunAsync(async () =>
                        {
                            object? res = method.Invoke(instance, null);
                            if (res is Task task) await task;
                        });
                    }
                    finally
                    {
                        if (instance is IDisposable disp) disp.Dispose();
                    }
                    passed++;
                    Console.WriteLine($"[PASS] {fullName} ({sw.ElapsedMilliseconds} ms)");
                }
                catch (TargetInvocationException tie) when (tie.InnerException is not null)
                {
                    failed++;
                    Console.WriteLine($"[FAIL] {fullName}: {tie.InnerException.Message}\n{tie.InnerException.StackTrace}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Console.WriteLine($"[FAIL] {fullName}: {ex.Message}\n{ex.StackTrace}");
                }
            }
        }

        Console.WriteLine($"\nTest Summary: {passed} passed, {failed} failed ({swTotal.ElapsedMilliseconds} ms)");
        return failed == 0 ? 0 : 1;
    }
}
