// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Xunit;

namespace Microsoft.Data.SqlClient.TestCommon;

public static class AssertUtilities
{
    /// <summary>
    /// Asserts that two values are equal, using <c>.Equals</c> if both values are not null, or
    /// <c>==</c> if at least one value is <see langword="null"/>. This alternative to
    /// <c>Assert.Equal</c> allows for a message to be emitted when the two values are not equal.
    /// </summary>
    public static void Equals(object? expectedValue, object? actualValue, string failMessage)
    {
        if (expectedValue == null || actualValue == null)
        {
            string msg = $"{failMessage}{Environment.NewLine}" +
                         $"Expected: {expectedValue}{Environment.NewLine}" +
                         $"Actual: {actualValue}";
            Assert.True(expectedValue == actualValue, msg);
        }
        else
        {
            string msg = $"{failMessage}{Environment.NewLine}" +
                         $"Expected: {expectedValue} ({expectedValue.GetType()}){Environment.NewLine}" +
                         $"Actual: {actualValue} ({actualValue.GetType()})";
            Assert.True(expectedValue.Equals(actualValue), msg);
        }
    }

    /// <summary>
    /// Asserts that <paramref name="actionThatFails"/> throws an exception of type
    /// <typeparamref name="TException"/> and optionally verifies that its message contains
    /// <paramref name="exceptionMessage"/>.
    /// </summary>
    public static TException Throws<TException>(
        Action actionThatFails,
        string? exceptionMessage = null)
        where TException : Exception
    {
        TException ex = Assert.Throws<TException>(actionThatFails);
        AssertMessageContains(ex, exceptionMessage);

        return ex;
    }

    /// <summary>
    /// Asserts that <paramref name="actionThatFails"/> throws an exception of type
    /// <typeparamref name="TException1"/> OR <typeparamref name="TException2"/> and optionally
    /// verifies that its message contains <paramref name="exceptionMessage"/>.
    /// </summary>
    public static Exception Throws<TException1, TException2>(
        Action actionThatFails,
        string? exceptionMessage = null)
        where TException1 : Exception
        where TException2 : Exception
    {
        Exception ex = Assert.ThrowsAny<Exception>(actionThatFails);

        string msg = $"Expected {typeof(TException1).Name} " +
                     $"or {typeof(TException2).Name}, " +
                     $"got: {ex.GetType()}";
        Assert.True(ex is TException1 or TException2, msg);

        AssertMessageContains(ex, exceptionMessage);

        return ex;
    }

    /// <summary>
    /// Asserts that <paramref name="actionThatFails"/> throws <typeparamref name="TException"/>
    /// whose <see cref="Exception.InnerException"/> is of type <typeparamref name="TInnerException"/>.
    /// Optionally verifies message text on both the outer and inner exceptions.
    /// </summary>
    public static TException ThrowsInner<TException, TInnerException>(
        Action actionThatFails,
        string? exceptionMessage = null,
        string? innerExceptionMessage = null)
        where TException : Exception
        where TInnerException : Exception
    {
        TException ex = Throws<TException>(actionThatFails, exceptionMessage);

        Assert.NotNull(ex.InnerException);
        Assert.IsType<TInnerException>(ex.InnerException, exactMatch: false);
        AssertInnerMessageContains(ex.InnerException, innerExceptionMessage);

        return ex;
    }

    /// <summary>
    /// Asserts that <paramref name="actionThatFails"/> throws <typeparamref name="TException"/>
    /// whose <see cref="Exception.InnerException"/> is either <typeparamref name="TInnerException"/>
    /// or <typeparamref name="TAlternateInnerException"/>. Use this when a race condition
    /// (e.g. disposal during an async read) may cause the inner exception type to vary
    /// between runs. The <paramref name="innerExceptionMessage"/> is only verified when the
    /// inner exception is <typeparamref name="TInnerException"/>.
    /// </summary>
    // @TODO: This has a very specific use-case and maybe doesn't qualify to be in common.
    public static TException ThrowsInnerWithAlternate<TException, TInnerException, TAlternateInnerException>(
        Action actionThatFails,
        string? exceptionMessage = null,
        string? innerExceptionMessage = null)
        where TException : Exception
        where TInnerException : Exception
        where TAlternateInnerException : Exception
    {
        TException ex = Throws<TException>(actionThatFails, exceptionMessage);

        Assert.NotNull(ex.InnerException);

        string notEitherMsg = $"Expected {typeof(TInnerException).Name} " +
                              $"or {typeof(TAlternateInnerException).Name}, " +
                              $"got: {ex.InnerException?.GetType()}";
        Assert.True(ex.InnerException is TInnerException or TAlternateInnerException, notEitherMsg);

        // GOTCHA: The inner exception message is only checked if the type is TInnerException. If
        //    it's TAlternateInnerException, we completely ignore the message.
        if (ex.InnerException is TInnerException)
        {
            AssertInnerMessageContains(ex.InnerException, innerExceptionMessage);
        }

        return ex;
    }

    private static void AssertMessageContains(Exception exception, string? expectedMessage)
    {
        if (expectedMessage is null)
        {
            return;
        }

        string msg = $"FAILED: Exception did not contain expected message.{Environment.NewLine}" +
                     $"Expected: {expectedMessage}{Environment.NewLine}" +
                     $"Actual: {exception.Message}";
        Assert.True(exception.Message.Contains(expectedMessage), msg);
    }

    private static void AssertInnerMessageContains(Exception exception, string? expectedMessage)
    {
        if (expectedMessage is null)
        {
            return;
        }

        // Yes yes, this is basically the same as AssertMessageContains just with "Inner" added...
        string msg = $"FAILED: Inner Exception did not contain expected message.{Environment.NewLine}" +
                     $"Expected: {expectedMessage}{Environment.NewLine}" +
                     $"Actual: {exception.Message}";
        Assert.True(exception.Message.Contains(expectedMessage), msg);
    }
}
