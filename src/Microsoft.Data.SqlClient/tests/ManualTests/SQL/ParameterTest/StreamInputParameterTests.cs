// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    /// <summary>
    /// Tests for stream input parameters (binary streams, text readers, XML).
    /// These tests run independently with their own baseline comparison.
    /// </summary>
    [Trait("Set", "3")]
    [Collection("ParameterBaselineTests")]
    public class StreamInputParameterTests
    {
        private readonly string _connStr;

        public StreamInputParameterTests()
        {
            _connStr = DataTestUtility.TCPConnectionString;
        }

        /// <summary>
        /// Verifies that streaming binary, text and XML parameters produces the expected output
        /// for the current build configuration.
        /// </summary>
        [Trait("category", "flaky")]
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup),
            nameof(DataTestUtility.IsNotAzureSynapse))]
        public void StreamInputParameterTest()
        {
            // Arrange
            const string OutputPath = "StreamInputParameter.out";
            // Only Debug builds exercise the AsyncDebugScope scenarios.
#if DEBUG
            const string BaselinePath = "StreamInputParameter_DebugMode.bsl";
#else
            const string BaselinePath = "StreamInputParameter_ReleaseMode.bsl";
#endif

            // Act
            CaptureOutput(OutputPath);

            // Assert
            string diff = FindDiffFromBaseline(BaselinePath, OutputPath);
            Assert.True(
                string.IsNullOrEmpty(diff),
                "Stream input parameter output differs from the baseline:\n" +
                $"Baseline: {Path.GetFullPath(BaselinePath)}\n" +
                $"Output: {Path.GetFullPath(OutputPath)}\n{diff}");
        }

        /// <summary>
        /// Captures normalized console output for comparison without closing the runner's writer.
        /// </summary>
        /// <param name="outputPath">The file to overwrite with the streaming test output.</param>
        private void CaptureOutput(string outputPath)
        {
            CultureInfo previousCulture = Thread.CurrentThread.CurrentCulture;
            TextWriter previousOutput = Console.Out;
            using var writer = new TvpTest.CarriageReturnLineFeedReplacer(
                new StreamWriter(outputPath, append: false, Encoding.UTF8));
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("en-US");
                Console.SetOut(writer);

                // The baseline retains the header from the original TVP test.
                Console.WriteLine("Starting test 'TvpTest'");
                StreamInputParam.Run(_connStr);
            }
            finally
            {
                Console.SetOut(previousOutput);
                Thread.CurrentThread.CurrentCulture = previousCulture;
            }
        }

        /// <summary>Compares the captured output with the baseline line by line.</summary>
        /// <param name="baselinePath">The expected output file.</param>
        /// <param name="outputPath">The captured output file.</param>
        /// <returns>The differences, or an empty string when the files match.</returns>
        private static string FindDiffFromBaseline(string baselinePath, string outputPath)
        {
            var expectedLines = File.ReadAllLines(baselinePath);
            var outputLines = File.ReadAllLines(outputPath);

            var comparisonSb = new StringBuilder();

            var expectedLength = expectedLines.Length;
            var outputLength = outputLines.Length;
            var findDiffLength = Math.Min(expectedLength, outputLength);

            for (var lineNo = 0; lineNo < findDiffLength; lineNo++)
            {
                if (!expectedLines[lineNo].Equals(outputLines[lineNo]))
                {
                    comparisonSb.AppendLine($"** DIFF at line {lineNo + 1}");
                    comparisonSb.AppendLine($"Actual: {outputLines[lineNo]}");
                    comparisonSb.AppendLine($"Expected: {expectedLines[lineNo]}");
                }
            }

            if (expectedLength != outputLength)
            {
                bool missing = expectedLength > outputLength;
                string[] longerFile = missing ? expectedLines : outputLines;
                comparisonSb.AppendLine(missing ? "** MISSING" : "** EXTRA");
                for (var lineNo = findDiffLength; lineNo < longerFile.Length; lineNo++)
                {
                    comparisonSb.AppendLine($"{lineNo + 1}: {longerFile[lineNo]}");
                }
            }

            return comparisonSb.ToString();
        }
    }
}
