using System.Diagnostics;

namespace HotWaterGas_BE.Tests;

/// <summary>
/// A minimal test runner.
/// </summary>
/// <remarks>
/// <para>
/// This project deliberately has no <c>PackageReference</c> entries, so
/// it cannot use xUnit, MSTest, or <c>Microsoft.NET.Test.Sdk</c>: none of
/// those packages are available in any offline NuGet source on this
/// machine, and the Stage D spec forbids external package downloads.
/// </para>
/// <para>
/// This type is therefore a deliberately small, self-contained runner:
/// explicit test registration, a handful of assertions, per-test
/// pass/fail reporting, and a non-zero exit code when anything fails.
/// It is not a framework and does not try to be one — it does exactly
/// what these tests need, no more.
/// </para>
/// <para>
/// If the offline dependency situation changes, this runner can be
/// replaced by a standard test project without touching the tests
/// themselves: each test is a plain async method that throws on failure.
/// </para>
/// </remarks>
public static class TestRunner
{
    private static readonly List<(string Suite, string Name, Func<Task> Body)> Tests = new();

    /// <summary>
    /// Register a test. The body throws to signal failure.
    /// </summary>
    /// <param name="suite">The grouping the test is reported under.</param>
    /// <param name="name">A descriptive name for the test.</param>
    /// <param name="body">The test body.</param>
    public static void Test(string suite, string name, Func<Task> body)
    {
        Tests.Add((suite, name, body));
    }

    /// <summary>
    /// Register a test with a synchronous body.
    /// </summary>
    public static void Test(string suite, string name, Action body) =>
        Test(suite, name, () => { body(); return Task.CompletedTask; });

    /// <summary>
    /// Run every registered test and return a process exit code.
    /// </summary>
    /// <returns>0 when every test passed, 1 otherwise.</returns>
    public static async Task<int> RunAsync()
    {
        int passed = 0;
        var failures = new List<(string Suite, string Name, Exception Error)>();
        string? currentSuite = null;
        var stopwatch = Stopwatch.StartNew();

        foreach (var (suite, name, body) in Tests)
        {
            if (suite != currentSuite)
            {
                currentSuite = suite;
                Console.WriteLine();
                Console.WriteLine($"── {suite} " + new string('─', Math.Max(0, 60 - suite.Length)));
            }

            try
            {
                await body();
                passed++;
                Console.WriteLine($"  PASS  {name}");
            }
            catch (Exception ex)
            {
                failures.Add((suite, name, ex));
                Console.WriteLine($"  FAIL  {name}");
                Console.WriteLine($"        {ex.GetType().Name}: {ex.Message}");
            }
        }

        stopwatch.Stop();

        Console.WriteLine();
        Console.WriteLine(new string('═', 66));
        Console.WriteLine(
            $"Tests: {Tests.Count}   Passed: {passed}   "
            + $"Failed: {failures.Count}   Skipped: 0   "
            + $"Duration: {stopwatch.ElapsedMilliseconds} ms");

        if (failures.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Failures:");
            foreach (var (suite, name, error) in failures)
            {
                Console.WriteLine($"  • {suite} → {name}");
                Console.WriteLine($"      {error.GetType().Name}: {error.Message}");
                var stack = error.StackTrace?.Split('\n').FirstOrDefault()?.Trim();
                if (!string.IsNullOrWhiteSpace(stack))
                {
                    Console.WriteLine($"      {stack}");
                }
            }
        }

        Console.WriteLine(new string('═', 66));
        return failures.Count == 0 ? 0 : 1;
    }
}

/// <summary>
/// Thrown when an assertion fails.
/// </summary>
public sealed class AssertionException : Exception
{
    public AssertionException(string message) : base(message) { }
}

/// <summary>
/// The available assertions.
/// </summary>
public static class Assert
{
    /// <summary>Assert that a condition holds.</summary>
    public static void True(bool condition, string because)
    {
        if (!condition)
        {
            throw new AssertionException($"Expected true: {because}");
        }
    }

    /// <summary>Assert that a condition does not hold.</summary>
    public static void False(bool condition, string because)
    {
        if (condition)
        {
            throw new AssertionException($"Expected false: {because}");
        }
    }

    /// <summary>Assert that two values are equal.</summary>
    public static void Equal<T>(T expected, T actual, string because)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new AssertionException(
                $"{because}\n  expected: {Format(expected)}\n  actual:   {Format(actual)}");
        }
    }

    /// <summary>Assert that two values are not equal.</summary>
    public static void NotEqual<T>(T notExpected, T actual, string because)
    {
        if (EqualityComparer<T>.Default.Equals(notExpected, actual))
        {
            throw new AssertionException(
                $"{because}\n  expected NOT: {Format(notExpected)}\n  actual:       {Format(actual)}");
        }
    }

    /// <summary>Assert that a string is null or whitespace.</summary>
    public static void NullOrWhiteSpace(string? value, string because)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            throw new AssertionException(
                $"{because}\n  expected null/whitespace, actual: {Format(value)}");
        }
    }

    /// <summary>Assert that a string is neither null nor whitespace.</summary>
    public static void NotNullOrWhiteSpace(string? value, string because)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new AssertionException($"{because}\n  expected a non-empty value");
        }
    }

    /// <summary>Assert that a reference is null.</summary>
    public static void Null(object? value, string because)
    {
        if (value is not null)
        {
            throw new AssertionException($"{because}\n  expected null, actual: {Format(value)}");
        }
    }

    /// <summary>Assert that a reference is not null, and return it.</summary>
    public static T NotNull<T>(T? value, string because) where T : class
    {
        if (value is null)
        {
            throw new AssertionException($"{because}\n  expected a non-null value");
        }

        return value;
    }

    /// <summary>Assert that a collection contains an item.</summary>
    public static void Contains<T>(IEnumerable<T> collection, T item, string because)
    {
        if (!collection.Contains(item))
        {
            throw new AssertionException($"{because}\n  {Format(item)} was not found");
        }
    }

    /// <summary>Assert that a string contains a substring.</summary>
    public static void Contains(string haystack, string needle, string because)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new AssertionException(
                $"{because}\n  expected to contain: {Format(needle)}\n  actual: {Format(haystack)}");
        }
    }

    /// <summary>Assert that a string does not contain a substring.</summary>
    public static void DoesNotContain(string haystack, string needle, string because)
    {
        if (haystack.Contains(needle, StringComparison.Ordinal))
        {
            throw new AssertionException(
                $"{because}\n  expected NOT to contain: {Format(needle)}\n  actual: {Format(haystack)}");
        }
    }

    /// <summary>Assert that an action throws a specific exception type.</summary>
    public static async Task<TException> ThrowsAsync<TException>(
        Func<Task> action,
        string because)
        where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new AssertionException(
                $"{because}\n  expected {typeof(TException).Name}, got {other.GetType().Name}: {other.Message}");
        }

        throw new AssertionException($"{because}\n  expected {typeof(TException).Name}, but nothing was thrown");
    }

    /// <summary>Assert that an action throws a specific exception type.</summary>
    public static TException Throws<TException>(Action action, string because)
        where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException expected)
        {
            return expected;
        }
        catch (Exception other)
        {
            throw new AssertionException(
                $"{because}\n  expected {typeof(TException).Name}, got {other.GetType().Name}: {other.Message}");
        }

        throw new AssertionException($"{because}\n  expected {typeof(TException).Name}, but nothing was thrown");
    }

    private static string Format(object? value) => value switch
    {
        null => "<null>",
        string s => $"\"{s}\"",
        _ => value.ToString() ?? "<null>",
    };
}
