using System.CommandLine;

namespace Microsoft.Data.SqlClient.Tools.PackageCompatibility;

/// <summary>
/// Contains the application entry point responsible for parsing command-line arguments and
/// delegating execution to <see cref="App"/>.
/// </summary>
public static class EntryPoint
{
    /// <summary>
    /// Application entry point. Parses command-line arguments and executes the connectivity test.
    /// </summary>
    /// <param name="args">Command-line arguments.</param>
    /// <returns>0 on success; non-zero on failure.</returns>
    public static int Main(string[] args)
    {
        Option<string> connectionStringOption = new("--connection-string", "-c")
        {
            Description =
                "The ADO.NET connection string used to connect to SQL Server. " +
                "Supports SQL, Entra ID, and integrated authentication modes.",
            Required = true
        };

        Option<bool> logOption = new("--log-events", "-l")
        {
            Description = "Enable SqlClient event emission to the console."
        };

        Option<bool> traceOption = new("--trace", "-t")
        {
            Description = "Pauses execution to allow dotnet-trace to be attached."
        };

        Option<bool> verboseOption = new("--verbose", "-v")
        {
            Description = "Enable verbose output with detailed error information."
        };

        RootCommand rootCommand = new(
            $"""
            {App.AppName}
            -----------------------------------------

            Validates SqlClient connectivity using EntraID (formerly Azure Active Directory)
            authentication.  Connects to SQL Server using the supplied connection string,
            which must specify the authentication method.

            Supply specific package versions when building to test different versions of the
            SqlClient suite, for example:

              -p:AbstractionsVersion=8.0.0
              -p:AkvProviderVersion=8.0.0
              -p:AzureVersion=8.0.0
              -p:LoggingVersion=8.0.0
              -p:SqlClientVersion=8.0.0
              -p:SqlServerVersion=1.0.0

            Current package versions:
              Logging:       {PackageVersions.MicrosoftDataSqlClientInternalLogging}
              Abstractions:  {PackageVersions.MicrosoftDataSqlClientExtensionsAbstractions}
              SqlClient:     {PackageVersions.MicrosoftDataSqlClient}
              SqlServer:     {PackageVersions.MicrosoftSqlServerServer}
              AKV Provider:  {PackageVersions.MicrosoftDataSqlClientAlwaysEncryptedAzureKeyVaultProvider}
              Azure:         {PackageVersions.MicrosoftDataSqlClientExtensionsAzureVersion}
            """)
        {
            connectionStringOption,
            logOption,
            traceOption,
            verboseOption
        };

        rootCommand.SetAction(parseResult =>
        {
            App.RunOptions options = new()
            {
                ConnectionString = parseResult.GetValue(connectionStringOption)!,
                LogEvents = parseResult.GetValue(logOption),
                Trace = parseResult.GetValue(traceOption),
                Verbose = parseResult.GetValue(verboseOption)
            };

            using App app = new();
            return app.Run(options);
        });

        return rootCommand.Parse(args).Invoke();
    }
}
