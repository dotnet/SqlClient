// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text;

namespace Microsoft.Data.SqlClient.TestCommon;

public static class NameUtilities
{
    /// <summary>
    /// Generate a long unique database object name, whose maximum length is
    /// 96 characters, with the format:
    ///
    ///   <c>{Prefix}_{GuidParts}_{UserName}_{MachineName}</c>
    ///
    /// The Prefix will be truncated to satisfy the overall maximum length.
    ///
    /// The GUID Parts will be the characters from the 1st and 4th blocks
    /// from a traditional string representation, as shown here:
    ///
    /// <code>
    ///   7ff01cb8-88c7-11f0-b433-00155d7e531e
    ///   ^^^^^^^^           ^^^^
    /// </code>
    ///
    /// These 2 parts typically comprise a timestamp and clock sequence,
    /// most likely to be unique for tests that generate names in quick
    /// succession.  The 12 characters are concatenated together without any
    /// separators.
    ///
    /// The UserName and MachineName are obtained from the Environment,
    /// and will be truncated to satisfy the maximum overall length.
    /// </summary>
    ///
    /// <param name="prefix">
    /// The prefix to use when generating the unique name, truncated to at
    /// most 32 characters.
    ///
    /// This should not contain any characters that cannot be used in
    /// database object names.  See:
    ///
    /// https://learn.microsoft.com/en-us/sql/relational-databases/databases/database-identifiers?view=sql-server-ver17#rules-for-regular-identifiers
    /// </param>
    ///
    /// <param name="escape">
    /// When true, the entire generated name will be enclosed in square
    /// brackets, for example:
    ///
    ///   <c>[MyPrefix_7ff01cb811f0_test_user_ci_agent_machine_name]</c>
    /// </param>
    ///
    /// <returns>
    /// A unique database object name, no more than 96 characters long.
    /// </returns>
    public static string GenerateLongName(string prefix, bool escape = true)
    {
        StringBuilder name = new(96);

        if (escape)
        {
            name.Append('[');
        }

        if (prefix.Length > 32)
        {
            prefix = prefix.Substring(0, 32);
        }

        name.Append(prefix);
        name.Append('_');
        name.Append(GetGuidParts());
        name.Append('_');

        var suffix =
            Environment.UserName + '_' +
            Environment.MachineName;

        int maxSuffixLength = 96 - name.Length;
        if (escape)
        {
            --maxSuffixLength;
        }
        if (suffix.Length > maxSuffixLength)
        {
            suffix = suffix.Substring(0, maxSuffixLength);
        }

        name.Append(suffix);

        if (escape)
        {
            name.Append(']');
        }

        return name.ToString();
    }

    /// <summary>
    /// Generate a short unique database object name, whose maximum length
    /// is 30 characters, with the format:
    ///
    ///   <c>{Prefix}_{GuidParts}</c>
    ///
    /// The Prefix will be truncated to satisfy the overall maximum length.
    ///
    /// The GUID parts will be the characters from the 1st and 4th blocks
    /// from a traditional string representation, as shown here:
    ///
    /// <code>
    ///   7ff01cb8-88c7-11f0-b433-00155d7e531e
    ///   ^^^^^^^^           ^^^^
    /// </code>
    ///
    /// These 2 parts typically comprise a timestamp and clock sequence,
    /// most likely to be unique for tests that generate names in quick
    /// succession.  The 12 characters are concatenated together without any
    /// separators.
    /// </summary>
    ///
    /// <param name="prefix">
    /// The prefix to use when generating the unique name, truncated to at
    /// most 18 characters when false, and 16 characters when true.
    ///
    /// This should not contain any characters that cannot be used in
    /// database object names.  See:
    ///
    /// https://learn.microsoft.com/en-us/sql/relational-databases/databases/database-identifiers?view=sql-server-ver17#rules-for-regular-identifiers
    /// </param>
    ///
    /// <param name="escape">
    /// When true, the entire generated name will be enclosed in square
    /// brackets, for example:
    ///
    ///   <c>[MyPrefix_7ff01cb811f0]</c>
    /// </param>
    ///
    /// <returns>
    /// A unique database object name, no more than 30 characters long, including brackets.
    /// </returns>
    public static string GenerateShortName(string prefix, bool escape = true)
    {
        StringBuilder name = new(30);

        if (escape)
        {
            name.Append('[');
        }

        int maxPrefixLength = escape ? 15 : 17;
        if (prefix.Length > maxPrefixLength)
        {
            prefix = prefix.Substring(0, maxPrefixLength);
        }

        name.Append(prefix);         // Max 17 chars
        name.Append('_');            // + 1
        name.Append(GetGuidParts()); // + 12
                                     // = 30

        if (escape)
        {
            name.Append(']');
        }

        return name.ToString();
    }

    /// <summary>
    /// Generate a new GUID and return the characters from its 1st and 4th
    /// parts, as shown here:
    ///
    /// <code>
    ///   7ff01cb8-88c7-11f0-b433-00155d7e531e
    ///   ^^^^^^^^           ^^^^
    /// </code>
    ///
    /// These 12 characters are concatenated together without any
    /// separators.  These 2 parts typically comprise a timestamp and clock
    /// sequence, most likely to be unique for tests that generate names in
    /// quick succession.
    /// </summary>
    private static string GetGuidParts()
    {
        var guid = Guid.NewGuid().ToString();
        // GOTCHA: The slice operator is inclusive of the start index and
        // exclusive of the end index!
        return guid.Substring(0, 8) + guid.Substring(19, 4);
    }
}
