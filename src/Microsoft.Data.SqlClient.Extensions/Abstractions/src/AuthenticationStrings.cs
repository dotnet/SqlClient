// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Configuration;
using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient.Internal;
using Strings = Microsoft.Data.SqlClient.Authentication.Strings;

namespace Microsoft.Data.SqlClient;

/// <summary>
/// Creates localized authentication error messages and exceptions using resources owned by
/// Abstractions, without depending on the driver assembly's resource helpers.
/// </summary>
internal static class AuthenticationStrings
{
    /// <summary>
    /// Retrieves a resource using the current UI culture and formats it using the current culture.
    /// Recoverable lookup or formatting failures are logged and produce a fallback containing
    /// the resource key and argument values.
    /// </summary>
    /// <param name="key">The authentication resource key used in diagnostic and fallback messages.</param>
    /// <param name="getFormat">The generated accessor, invoked inside the fallback guard.</param>
    /// <param name="args">Values to substitute into the resource's format placeholders.</param>
    /// <returns>The localized message, or a generic diagnostic message if formatting fails.</returns>
    internal static string Format(string key, Func<string?> getFormat, params object?[]? args)
    {
        try
        {
            // UI culture selects the translation; current culture formats any argument values.
            string? format = getFormat();
            if (format is not null)
            {
                return string.Format(CultureInfo.CurrentCulture, format, args!);
            }

            SqlClientEventSource.Log.TryTraceEvent(
                "AuthenticationStrings.Format | Resource '{0}' was not found. Check the authentication resource keys and deployed resource assemblies; using a fallback message.",
                key);
        }
        catch (Exception e) when (ExceptionHelpers.IsRecoverableException(e))
        {
            SqlClientEventSource.Log.TryTraceEvent(
                "AuthenticationStrings.Format | Resource '{0}' could not be formatted ({1}). Check the deployed resource assemblies, format placeholders and argument values; using a fallback message.",
                key, e.GetType().FullName);
        }

        // Keep resource or argument failures from hiding the authentication error being reported.
        // Include the key and safely formatted values so the fallback still identifies the failure.
        args ??= Array.Empty<object>();
        var builder = new StringBuilder();
        builder.Append(key).Append(": [");
        for (int i = 0; i < args.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(FormatArgument(args[i]));
        }
        return builder.Append(']').ToString();
    }

    /// <summary>Returns the localized validation message for an empty access token.</summary>
    internal static string EmptyAccessToken() =>
        Format(nameof(Strings.SQL_EmptyAccessToken), static () => Strings.SQL_EmptyAccessToken);

    /// <summary>
    /// Formats an argument using the current culture. Recoverable formatting failures are logged
    /// and replaced with a type-name placeholder; fatal runtime errors propagate.
    /// </summary>
    /// <param name="argument">The value to format, or null.</param>
    /// <returns>
    /// The formatted value, "&lt;null&gt;" for null, or "&lt;unformattable: type-name&gt;" if the
    /// value cannot be formatted.
    /// </returns>
    internal static string FormatArgument(object? argument)
    {
        if (argument is null)
        {
            return "<null>";
        }

        try
        {
            return string.Format(CultureInfo.CurrentCulture, "{0}", argument);
        }
        catch (Exception e) when (ExceptionHelpers.IsRecoverableException(e))
        {
            string typeName = argument.GetType().FullName ?? argument.GetType().Name;
            SqlClientEventSource.Log.TryTraceEvent(
                "AuthenticationStrings.Format | Argument of type '{0}' could not be formatted ({1}); using a type-name placeholder. Check the argument's formatting implementation.",
                typeName, e.GetType().FullName);
            return "<unformattable: " + typeName + ">";
        }
    }

    /// <summary>
    /// Creates an argument exception for a provider construction failure, preserving its cause.
    /// </summary>
    /// <param name="authentication">The configured authentication method.</param>
    /// <param name="type">The configured provider type name.</param>
    /// <param name="e">The exception that caused construction to fail.</param>
    /// <returns>An exception containing the localized message and original exception.</returns>
    internal static ArgumentException CannotCreateAuthProvider(string authentication, string type, Exception e) =>
        new ArgumentException(Format(nameof(Strings.SQL_CannotCreateAuthProvider),
            static () => Strings.SQL_CannotCreateAuthProvider, authentication, type), e);

    /// <summary>
    /// Creates an argument exception for an authentication initializer construction failure,
    /// preserving its cause.
    /// </summary>
    /// <param name="type">The configured initializer type name.</param>
    /// <param name="e">The exception that caused construction to fail.</param>
    /// <returns>An exception containing the localized message and original exception.</returns>
    internal static ArgumentException CannotCreateSqlAuthInitializer(string type, Exception e) =>
        new ArgumentException(Format(nameof(Strings.SQL_CannotCreateAuthInitializer),
            static () => Strings.SQL_CannotCreateAuthInitializer, type), e);

    /// <summary>
    /// Creates a not-supported exception when a provider rejects its configured authentication method.
    /// </summary>
    /// <param name="authentication">The unsupported authentication method.</param>
    /// <param name="type">The configured provider type name.</param>
    /// <returns>An exception identifying the provider and unsupported method.</returns>
    internal static NotSupportedException UnsupportedAuthenticationByProvider(string authentication, string type) =>
        new NotSupportedException(Format(nameof(Strings.SQL_UnsupportedAuthenticationByProvider),
            static () => Strings.SQL_UnsupportedAuthenticationByProvider, type, authentication));

    /// <summary>
    /// Creates a not-supported exception for an unrecognized authentication method name.
    /// </summary>
    /// <param name="authentication">The unrecognized configured authentication method.</param>
    /// <returns>An exception identifying the unsupported method.</returns>
    internal static NotSupportedException UnsupportedAuthentication(string authentication) =>
        new NotSupportedException(Format(nameof(Strings.SQL_UnsupportedAuthentication),
            static () => Strings.SQL_UnsupportedAuthentication, authentication));

    /// <summary>Creates an error for an incompatible authentication provider collection.</summary>
    /// <returns>A localized configuration error.</returns>
    internal static ConfigurationErrorsException InvalidAuthenticationProviderCollection() =>
        new ConfigurationErrorsException(Format(nameof(Strings.SQL_InvalidAuthenticationProviderCollection),
            static () => Strings.SQL_InvalidAuthenticationProviderCollection));

    /// <summary>Creates an error for a configured broker value that is not a Boolean.</summary>
    /// <param name="value">The invalid configured value.</param>
    /// <returns>A localized configuration error identifying the invalid value.</returns>
    internal static ConfigurationErrorsException InvalidAuthenticationBrokerValue(string value) =>
        new ConfigurationErrorsException(Format(nameof(Strings.SQL_InvalidAuthenticationBrokerValue),
            static () => Strings.SQL_InvalidAuthenticationBrokerValue, value));

    /// <summary>Creates an error for a missing authentication configuration property.</summary>
    /// <param name="name">The missing property name.</param>
    /// <returns>A localized configuration error identifying the missing property.</returns>
    internal static ConfigurationErrorsException MissingAuthenticationConfigurationProperty(string name) =>
        new ConfigurationErrorsException(Format(nameof(Strings.SQL_MissingAuthenticationConfigurationProperty),
            static () => Strings.SQL_MissingAuthenticationConfigurationProperty, name));

    /// <summary>Creates an error for an authentication property that is not a string.</summary>
    /// <param name="name">The incompatible property name.</param>
    /// <returns>A localized configuration error identifying the incompatible property.</returns>
    internal static ConfigurationErrorsException InvalidAuthenticationConfigurationPropertyType(string name) =>
        new ConfigurationErrorsException(Format(nameof(Strings.SQL_InvalidAuthenticationConfigurationPropertyType),
            static () => Strings.SQL_InvalidAuthenticationConfigurationPropertyType, name));

    /// <summary>Creates an error for an incompatible authentication section handler.</summary>
    /// <param name="name">The configuration section name.</param>
    /// <param name="expectedType">The expected handler type name.</param>
    /// <param name="actualType">The actual handler type name.</param>
    /// <returns>A localized configuration error identifying both handler types.</returns>
    internal static ConfigurationErrorsException InvalidAuthenticationConfigurationHandler(
        string name, string expectedType, string actualType) =>
        new ConfigurationErrorsException(Format(
            nameof(Strings.SQL_InvalidAuthenticationConfigurationHandler),
            static () => Strings.SQL_InvalidAuthenticationConfigurationHandler, name, expectedType, actualType));

    /// <summary>Creates an error for a null or incompatible configured initializer instance.</summary>
    /// <returns>A localized activation error.</returns>
    internal static InvalidOperationException InvalidAuthenticationInitializerInstance() =>
        new InvalidOperationException(Format(nameof(Strings.SQL_InvalidAuthenticationInitializerInstance),
            static () => Strings.SQL_InvalidAuthenticationInitializerInstance));

    /// <summary>Creates an error for a null or incompatible configured provider instance.</summary>
    /// <returns>A localized activation error.</returns>
    internal static InvalidOperationException InvalidAuthenticationProviderInstance() =>
        new InvalidOperationException(Format(nameof(Strings.SQL_InvalidAuthenticationProviderInstance),
            static () => Strings.SQL_InvalidAuthenticationProviderInstance));

    /// <summary>Creates an error when a configured provider registration is refused.</summary>
    /// <param name="authentication">The configured authentication method.</param>
    /// <param name="type">The configured provider type name.</param>
    /// <returns>A localized registration error identifying the provider and method.</returns>
    internal static InvalidOperationException CannotRegisterAuthProvider(string authentication, string type) =>
        new InvalidOperationException(Format(nameof(Strings.SQL_CannotRegisterAuthProvider),
            static () => Strings.SQL_CannotRegisterAuthProvider, authentication, type));
}
