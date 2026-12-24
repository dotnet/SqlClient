namespace EncryptionInfoSamples;

using System;
using System.Threading.Tasks;

/// <summary>
/// Runs the connection encryption information samples.
/// </summary>
internal static class Runner
{
    private const string Usage =
        "Usage: EncryptionInfoSamples [connection|exception|all]\n" +
        "  connection  SqlConnection.EncryptionInfo after Open and OpenAsync succeed\n" +
        "  exception   SqlException.EncryptionInfo after Open and OpenAsync fail validation\n" +
        "  all         both samples (default)\n" +
        "Set SQLCLIENT_SAMPLE_CONNECTION_STRING to a connection string first.";

    private static async Task<int> Main(string[] args)
    {
        string which = args.Length > 0 ? args[0].ToLowerInvariant() : "all";
        switch (which)
        {
            case "connection":
                return await SqlConnection_EncryptionInfo.Program.Main();
            case "exception":
                return await SqlException_EncryptionInfo.Program.Main();
            case "all":
                Console.WriteLine("== SqlConnection.EncryptionInfo ==");
                int connectionResult = await SqlConnection_EncryptionInfo.Program.Main();
                Console.WriteLine();
                Console.WriteLine("== SqlException.EncryptionInfo ==");
                int exceptionResult = await SqlException_EncryptionInfo.Program.Main();
                return Math.Max(connectionResult, exceptionResult);
            default:
                Console.WriteLine(Usage);
                return 2;
        }
    }
}
