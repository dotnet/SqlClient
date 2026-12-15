namespace SqlDataReader_GetFieldValue_Json;

// <Snippet1>
using System.Text.Json;
using Microsoft.Data.SqlClient;

class NativeJsonExample
{
    // The reader is positioned on a row with a non-null native json column.
    static int CountJsonProperties(SqlDataReader reader, int ordinal)
    {
        var json = new Utf8JsonReader(reader.GetFieldValue<byte[]>(ordinal));
        int count = 0;
        while (json.Read())
        {
            if (json.TokenType == JsonTokenType.PropertyName)
            {
                count++;
            }
        }
        return count;
    }
}
// </Snippet1>
