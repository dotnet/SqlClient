// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

// <CrossCollation>
using System;
using System.Data;
using Microsoft.Data.SqlClient;

public static class CrossCollationExample
{
    public static void Copy(string connectionString)
    {
        using SqlConnection source = new(connectionString);
        using SqlConnection destination = new(connectionString);
        source.Open();
        destination.Open();

        using SqlCommand createSource = new(
            "CREATE TABLE #Source (Value varchar(79) COLLATE French_100_BIN);", source);
        createSource.ExecuteNonQuery();

        using SqlCommand insertSource = new("INSERT INTO #Source VALUES (@value);", source);
        insertSource.Parameters.Add("@value", SqlDbType.NVarChar, 4).Value = "Caf\u00e9";
        insertSource.ExecuteNonQuery();

        using SqlCommand createDestination = new(@"
CREATE TABLE #Destination
    (Value varchar(79) COLLATE SQL_Latin1_General_CP1_CI_AS);", destination);
        createDestination.ExecuteNonQuery();

        using SqlCommand select = new("SELECT Value FROM #Source", source);
        using SqlDataReader reader = select.ExecuteReader();
        using SqlBulkCopy copy = new(destination) { DestinationTableName = "#Destination" };
        copy.WriteToServer(reader);

        using SqlCommand verify = new("SELECT Value FROM #Destination", destination);
        Console.WriteLine(verify.ExecuteScalar());
    }
}
// </CrossCollation>
