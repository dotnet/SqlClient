// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Configuration;
using System.Diagnostics.Tracing;
using System.Globalization;
using System.Resources;
using Strings = Microsoft.Data.SqlClient.Authentication.Strings;

namespace Microsoft.Data.SqlClient.Extensions.Abstractions.Test;

/// <summary>Verifies authentication exception factories, resource lookup and safe formatting.</summary>
public class AuthenticationStringsTest
{
    /// <summary>Looks up expected messages without using the production formatter's fallback.</summary>
    private static readonly ResourceManager s_resources = new(
        "Microsoft.Data.SqlClient.Authentication.Strings", typeof(AuthenticationStrings).Assembly);

    /// <summary>Invalid provider collections produce a localized configuration error.</summary>
    [Fact]
    public void InvalidAuthenticationProviderCollection_InvalidCollection_ReturnsConfigurationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationProviderCollection();

        // Assert
        Assert.IsType<ConfigurationErrorsException>(error);
        Assert.Equal(GetExpectedMessage("SQL_InvalidAuthenticationProviderCollection"),
            error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Invalid broker values appear in the localized configuration error.</summary>
    [Fact]
    public void InvalidAuthenticationBrokerValue_InvalidValue_ReturnsConfigurationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationBrokerValue("invalid-value");

        // Assert
        Assert.IsType<ConfigurationErrorsException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_InvalidAuthenticationBrokerValue", "invalid-value"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Missing configuration properties are identified in the localized error.</summary>
    [Fact]
    public void MissingAuthenticationConfigurationProperty_MissingProperty_ReturnsConfigurationError()
    {
        // Act
        var error = AuthenticationStrings.MissingAuthenticationConfigurationProperty("property-name");

        // Assert
        Assert.IsType<ConfigurationErrorsException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_MissingAuthenticationConfigurationProperty", "property-name"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Incorrect property types produce a localized error identifying the property.</summary>
    [Fact]
    public void InvalidAuthenticationConfigurationPropertyType_InvalidType_ReturnsConfigurationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationConfigurationPropertyType(
            "property-name");

        // Assert
        Assert.IsType<ConfigurationErrorsException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_InvalidAuthenticationConfigurationPropertyType", "property-name"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Handler errors retain the section and both type names in their original order.</summary>
    [Fact]
    public void InvalidAuthenticationConfigurationHandler_InvalidHandler_ReturnsConfigurationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationConfigurationHandler(
            "section-name", "expected-type", "actual-type");

        // Assert
        Assert.IsType<ConfigurationErrorsException>(error);
        Assert.Equal(GetExpectedMessage("SQL_InvalidAuthenticationConfigurationHandler",
            "section-name", "expected-type", "actual-type"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Invalid initializer instances produce a localized activation error.</summary>
    [Fact]
    public void InvalidAuthenticationInitializerInstance_InvalidInstance_ReturnsActivationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationInitializerInstance();

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(GetExpectedMessage("SQL_InvalidAuthenticationInitializerInstance"),
            error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Invalid provider instances produce a localized activation error.</summary>
    [Fact]
    public void InvalidAuthenticationProviderInstance_InvalidInstance_ReturnsActivationError()
    {
        // Act
        var error = AuthenticationStrings.InvalidAuthenticationProviderInstance();

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(GetExpectedMessage("SQL_InvalidAuthenticationProviderInstance"),
            error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Registration errors identify the configured authentication method and provider.</summary>
    [Fact]
    public void CannotRegisterAuthProvider_RejectedProvider_ReturnsRegistrationError()
    {
        // Act
        var error = AuthenticationStrings.CannotRegisterAuthProvider("authentication", "provider-type");

        // Assert
        Assert.IsType<InvalidOperationException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_CannotRegisterAuthProvider", "authentication", "provider-type"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Provider construction errors retain their cause and format both identifiers.</summary>
    [Fact]
    public void CannotCreateAuthProvider_ConstructionFailure_PreservesCause()
    {
        // Arrange
        var cause = new InvalidOperationException("Construction failed.");

        // Act
        var error = AuthenticationStrings.CannotCreateAuthProvider(
            "authentication", "provider-type", cause);

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_CannotCreateAuthProvider", "authentication", "provider-type"), error.Message);
        Assert.Same(cause, error.InnerException);
    }

    /// <summary>Initializer construction errors retain their cause and configured type name.</summary>
    [Fact]
    public void CannotCreateSqlAuthInitializer_ConstructionFailure_PreservesCause()
    {
        // Arrange
        var cause = new InvalidOperationException("Construction failed.");

        // Act
        var error = AuthenticationStrings.CannotCreateSqlAuthInitializer("initializer-type", cause);

        // Assert
        Assert.IsType<ArgumentException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_CannotCreateAuthInitializer", "initializer-type"), error.Message);
        Assert.Same(cause, error.InnerException);
    }

    /// <summary>Unsupported provider errors format the provider before the authentication method.</summary>
    [Fact]
    public void UnsupportedAuthenticationByProvider_UnsupportedMethod_ReturnsNotSupportedError()
    {
        // Act
        var error = AuthenticationStrings.UnsupportedAuthenticationByProvider(
            "authentication", "provider-type");

        // Assert
        Assert.IsType<NotSupportedException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_UnsupportedAuthenticationByProvider", "provider-type", "authentication"),
            error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>Unsupported authentication errors identify the unrecognized method.</summary>
    [Fact]
    public void UnsupportedAuthentication_UnsupportedMethod_ReturnsNotSupportedError()
    {
        // Act
        var error = AuthenticationStrings.UnsupportedAuthentication("authentication");

        // Assert
        Assert.IsType<NotSupportedException>(error);
        Assert.Equal(GetExpectedMessage(
            "SQL_UnsupportedAuthentication", "authentication"), error.Message);
        Assert.Null(error.InnerException);
    }

    /// <summary>
    /// French is the stable satellite used to verify direct lookup, parent-culture lookup and
    /// neutral-English fallback for an untranslated culture.
    /// </summary>
    [Theory]
    // Expect the French translation for both "fr" and "fr-FR" cultures.
    [InlineData("fr", "L\u2019authentification \u00ab\u00a0unsupported\u00a0\u00bb n\u2019est pas prise en charge.")]
    [InlineData("fr-FR", "L\u2019authentification \u00ab\u00a0unsupported\u00a0\u00bb n\u2019est pas prise en charge.")]
    // Expect the English fallback for the Swedish culture, which we don't localize.
    [InlineData("sv-SE", "The authentication 'unsupported' is not supported.")]
    public void UnsupportedAuthentication_UICulture_ReturnsLocalizedOrNeutralMessage(string cultureName, string expected)
    {
        // Arrange
        CultureInfo originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);

            // Act
            var error = AuthenticationStrings.UnsupportedAuthentication("unsupported");

            // Assert
            Assert.Equal(expected, error.Message);
        }
        finally
        {
            // Cleanup
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    /// <summary>
    /// Resource selection follows the French UI culture while numeric formatting follows the
    /// distinct current culture, with both cultures restored after the assertion.
    /// </summary>
    [Fact]
    public void Format_DifferentUIAndFormattingCultures_UsesBothCultures()
    {
        // Arrange
        CultureInfo originalUICulture = CultureInfo.CurrentUICulture;
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

            // Act
            string message = AuthenticationStrings.Format(nameof(Strings.SQL_UnsupportedAuthentication),
                static () => Strings.SQL_UnsupportedAuthentication, 1234.5m);

            // Assert
            // The French template uses the English numeric decimal separator.
            Assert.Equal("L\u2019authentification \u00ab\u00a01234.5\u00a0\u00bb n\u2019est pas prise en charge.", message);
        }
        finally
        {
            // Cleanup
            CultureInfo.CurrentUICulture = originalUICulture;
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>Missing keys produce a diagnostic message with culture-formatted arguments.</summary>
    [Theory]
    [InlineData("en-US")]
    [InlineData("fr-FR")]
    public void Format_MissingResource_IncludesArgumentsAndLogs(string cultureName)
    {
        // Arrange
        using var listener = new AuthenticationTraceListener();
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            decimal value = 1234.5m;
            // Act
            string message = AuthenticationStrings.Format("MissingAuthenticationResource", static () => null,
                "provider-type", value, null);

            // Assert
            Assert.Equal("MissingAuthenticationResource: [provider-type, " +
                value.ToString(CultureInfo.CurrentCulture) + ", <null>]", message);
            Assert.Contains(listener.Messages, trace =>
                trace.Contains("AuthenticationStrings.Format") &&
                trace.Contains("MissingAuthenticationResource"));
        }
        finally
        {
            // Cleanup
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>A failed resource lookup must not replace the authentication error it reports.</summary>
    [Fact]
    public void Format_ResourceAccessorThrows_ReturnsFallbackAndLogs()
    {
        // Arrange
        using var listener = new AuthenticationTraceListener();
        const string key = nameof(Strings.SQL_UnsupportedAuthentication);

        // Act
        string message = AuthenticationStrings.Format(key, static () => throw new MissingManifestResourceException(),
            "unsupported");

        // Assert
        Assert.Equal(key + ": [unsupported]", message);
        Assert.Contains(listener.Messages, trace =>
            trace.Contains(key) && trace.Contains(nameof(MissingManifestResourceException)));
    }

    /// <summary>Incorrect placeholder counts fall back without replacing the intended exception.</summary>
    [Fact]
    public void Format_MissingPlaceholderArgument_PreservesIntendedException()
    {
        // Arrange
        using var listener = new AuthenticationTraceListener();
        var cause = new InvalidOperationException("Provider construction failed.");

        // Act
        var error = new ArgumentException(
            AuthenticationStrings.Format(nameof(Strings.SQL_CannotCreateAuthProvider),
                static () => Strings.SQL_CannotCreateAuthProvider, "authentication"), cause);

        // Assert
        Assert.Equal("SQL_CannotCreateAuthProvider: [authentication]", error.Message);
        Assert.Same(cause, error.InnerException);
        Assert.Contains(listener.Messages, trace => trace.Contains(nameof(FormatException)));
    }

    /// <summary>A null argument array yields an empty argument list in the diagnostic fallback.</summary>
    [Fact]
    public void Format_NullArgumentArray_ReturnsFallbackWithNoArguments()
    {
        // Act
        string message = AuthenticationStrings.Format(nameof(Strings.SQL_UnsupportedAuthentication),
            static () => Strings.SQL_UnsupportedAuthentication, null);

        // Assert
        Assert.Equal("SQL_UnsupportedAuthentication: []", message);
    }

    /// <summary>An argument that cannot format must not prevent rendering the remaining values.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("Authentication {0} is not supported.")]
    public void Format_ArgumentThrows_PreservesRemainingArguments(string? format)
    {
        // Arrange
        using var listener = new AuthenticationTraceListener();
        const string key = nameof(Strings.SQL_UnsupportedAuthentication);

        // Act
        string message = AuthenticationStrings.Format(key, () => format, new ThrowingArgument(), "provider-type");

        // Assert
        Assert.Equal(key + ": [<unformattable: " + typeof(ThrowingArgument).FullName +
            ">, provider-type]", message);
        Assert.Contains(listener.Messages, trace =>
            trace.Contains("AuthenticationStrings.Format") &&
            trace.Contains(nameof(InvalidOperationException)));
    }

    /// <summary>Null and string arguments retain their defined representations without resource lookup.</summary>
    [Theory]
    [InlineData(null, "<null>")]
    [InlineData("", "")]
    [InlineData("provider-type", "provider-type")]
    public void FormatArgumentPreservesNullAndStrings(object? argument, string expected)
    {
        Assert.Equal(expected, AuthenticationStrings.FormatArgument(argument));
    }

    /// <summary>Numeric argument formatting follows the current culture rather than an invariant default.</summary>
    [Theory]
    [InlineData("en-US", "1234.5")]
    [InlineData("fr-FR", "1234,5")]
    public void FormatArgumentUsesCurrentCulture(string cultureName, string expected)
    {
        CultureInfo originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(cultureName);
            Assert.Equal(expected, AuthenticationStrings.FormatArgument(1234.5m));
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }
    }

    /// <summary>Custom formattable arguments receive the current culture and the default format.</summary>
    [Fact]
    public void FormatArgumentUsesIFormattable()
    {
        var argument = new FormattableArgument();

        Assert.Equal("formatted", AuthenticationStrings.FormatArgument(argument));
        Assert.Same(CultureInfo.CurrentCulture, argument.Provider);
        Assert.Null(argument.Format);
    }

    /// <summary>Recoverable argument failures return a type-name placeholder and emit a diagnostic.</summary>
    [Fact]
    public void FormatArgumentFailureReturnsPlaceholderAndLogs()
    {
        using var listener = new AuthenticationTraceListener();

        Assert.Equal("<unformattable: " + typeof(ThrowingArgument).FullName + ">",
            AuthenticationStrings.FormatArgument(new ThrowingArgument()));
        Assert.Contains(listener.Messages, trace =>
            trace.Contains("Argument of type") &&
            trace.Contains(typeof(ThrowingArgument).FullName!) &&
            trace.Contains(nameof(InvalidOperationException)));
    }

    /// <summary>Fatal argument failures propagate unchanged instead of being hidden by a placeholder.</summary>
    [Fact]
    public void FormatArgumentFatalFailurePropagates()
    {
        var cause = new OutOfMemoryException("Simulated formatting failure.");

        Assert.Same(cause, Assert.Throws<OutOfMemoryException>(() =>
            AuthenticationStrings.FormatArgument(new ThrowingArgument(cause))));
    }

    /// <summary>
    /// Formats an expected message from the resources directly, so a missing key cannot pass
    /// through the production formatter's diagnostic fallback and make an assertion self-fulfilling.
    /// </summary>
    /// <param name="key">The expected authentication resource key.</param>
    /// <param name="args">Values substituted into the resource format string.</param>
    /// <returns>The localized resource message.</returns>
    private static string GetExpectedMessage(string key, params object?[] args)
    {
        string format = s_resources.GetString(key, CultureInfo.CurrentUICulture)
            ?? throw new InvalidOperationException($"Expected authentication resource '{key}' was not found.");
        return string.Format(CultureInfo.CurrentCulture, format, args);
    }

    private sealed class ThrowingArgument(Exception? exception = null)
    {
        /// <summary>Simulates a failure while producing an argument's textual value.</summary>
        public override string ToString() =>
            throw exception ?? new InvalidOperationException("Cannot format argument.");
    }

    private sealed class FormattableArgument : IFormattable
    {
        internal string? Format { get; private set; }
        internal IFormatProvider? Provider { get; private set; }

        /// <summary>Records the requested format and culture to verify composite formatting.</summary>
        /// <param name="format">The requested format string.</param>
        /// <param name="formatProvider">The culture used for formatting.</param>
        /// <returns>A recognizable formatted value.</returns>
        public string ToString(string? format, IFormatProvider? formatProvider)
        {
            Format = format;
            Provider = formatProvider;
            return "formatted";
        }

        /// <summary>Rejects ordinary formatting so tests require the IFormattable path.</summary>
        public override string ToString() => throw new InvalidOperationException("Use IFormattable.");
    }

    /// <summary>Captures message-generation diagnostics without altering the registry.</summary>
    private sealed class AuthenticationTraceListener : EventListener
    {
        internal ConcurrentQueue<string> Messages { get; } = new();

        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "Microsoft.Data.SqlClient.EventSource")
            {
                EnableEvents(eventSource, EventLevel.Informational, (EventKeywords)2);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventId == 3 && eventData.Payload?[0] is string message)
            {
                Messages.Enqueue(message);
            }
        }
    }
}
