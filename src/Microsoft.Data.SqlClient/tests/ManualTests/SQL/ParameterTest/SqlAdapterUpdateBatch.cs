// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Collections.Generic;
using System.Data;
using Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;
using Xunit;

namespace Microsoft.Data.SqlClient.ManualTesting.Tests
{
    [Trait("Set", "3")]
    public class SqlAdapterUpdateBatch
    {
        // TODO Synapse: Incorrect syntax near 'IF'.
        [ConditionalFact(typeof(DataTestUtility), nameof(DataTestUtility.AreConnStringsSetup), nameof(DataTestUtility.IsNotAzureSynapse))]
        public void SqlAdapterTest()
        {
            using SqlConnection connection = DataTestUtility.CreateConnection();
            connection.Open();

            // - Create test table
            const string testTableDefinition =
                "(" +
                "  [TransactionNumber] INT IDENTITY(1,1) NOT NULL PRIMARY KEY," +
                "  [Level] NVARCHAR(50) NOT NULL," +
                "  [Message] NVARCHAR(500) NOT NULL," +
                "  [EventTime] DATETIME NOT NULL" +
                ")";
            using Table testTable = new Table(connection, "adapterupdatebatch", testTableDefinition);


            ExecuteNonQueries(testTable.Name);
        }

        public class EventInfo
        {
            public string Level { get; set; }
            public string Message { get; set; }
            public DateTime EventTime { get; set; }

            public EventInfo()
            {
                EventTime = DateTime.Now;
            }
        }

        private static void ExecuteNonQueries(string tableName)
        {
            List<EventInfo> entities = new()
            {
                new EventInfo { Level = "L1", Message = "Message 1" },
                new EventInfo { Level = "L2", Message = "Message 2" },
                new EventInfo { Level = "L3", Message = "Message 3" },
                new EventInfo { Level = "L4", Message = "Message 4" },
            };

            var sql = "INSERT INTO " + tableName + "(Level, Message, EventTime)  VALUES(@Level, @Message, @EventTime)";
            using var connection = DataTestUtility.CreateConnection();
            using var adapter = new SqlDataAdapter();
            using var cmd = new SqlCommand(sql, connection);
            cmd.Parameters.Add(new SqlParameter("@Level", System.Data.SqlDbType.NVarChar, 50, "Level"));
            cmd.Parameters.Add(new SqlParameter("@Message", SqlDbType.NVarChar, 500, "Message"));
            cmd.Parameters.Add(new SqlParameter("@EventTime", SqlDbType.DateTime, 0, "EventTime"));
            cmd.UpdatedRowSource = UpdateRowSource.None;

            adapter.InsertCommand = cmd;
            adapter.UpdateBatchSize = 2;

            adapter.Update(ConvertToTable(entities));
        }
        private static DataTable ConvertToTable(List<EventInfo> entities)
        {
            var table = new DataTable(typeof(EventInfo).Name);

            table.Columns.Add("Level", typeof(string));
            table.Columns.Add("Message", typeof(string));
            table.Columns.Add("EventTime", typeof(DateTime));

            foreach (EventInfo entity in entities)
            {
                DataRow row = table.NewRow();
                row["Level"] = entity.Level;
                row["Message"] = entity.Message;
                row["EventTime"] = entity.EventTime;
                table.Rows.Add(row);
            }
            return table;
        }
    }
}
