// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Data;

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

/// <summary>
/// A transient table, created at the start of its scope and dropped when disposed.
/// </summary>
public sealed class Table : DatabaseObject<string>
{
    /// <summary>
    /// Initializes a new instance of the Table class using the specified SQL connection, table name prefix, and table
    /// definition.
    /// </summary>
    /// <remarks>
    /// If a table with the specified name already exists, it will be dropped automatically before
    /// creation.
    /// </remarks>
    /// <param name="connection">The SQL connection used to interact with the database.</param>
    /// <param name="namePrefix">The prefix for the table name. Can begin with '#' or '##' to indicate a temporary table.</param>
    /// <param name="definition">The SQL definition describing the structure of the table, including columns and data types.</param>
    /// <param name="schemaName">The raw name of an existing schema, or null to use SQL Server's default.</param>
    public Table(SqlConnection connection, string namePrefix, string definition, string? schemaName = null)
        : this(NameUtilities.GenerateLongName(namePrefix), connection, definition, schemaName)
    {
    }

    private Table(string escapedName, SqlConnection connection, string definition, string? schemaName = null)
        : base(connection, escapedName, CreateObject, DropObject, extendedState: definition, schemaName: schemaName)
    {
    }

    /// <summary>
    /// Creates a table with the exact caller-supplied, unquoted name.
    /// </summary>
    /// <param name="connection">The connection used to create and drop the table.</param>
    /// <param name="name">The unqualified table name.</param>
    /// <param name="definition">The SQL table definition.</param>
    /// <param name="schemaName">The raw name of an existing schema, or null to use SQL Server's default.</param>
    public static Table WithName(SqlConnection connection, string name, string definition, string? schemaName = null) =>
        new(NameUtilities.QuoteIdentifier(name), connection, definition, schemaName);

    /// <summary>
    /// Creates a disposable table with the Northwind Employees columns and primary key.
    /// </summary>
    /// <param name="connection">The connection to the database where the table will be created.</param>
    /// <param name="seedData">
    /// Whether to insert nine sample employees with compact photo and notes values.
    /// </param>
    /// <returns>A uniquely named table that the caller must dispose.</returns>
    public static Table CreateNorthwindEmployees(SqlConnection connection, bool seedData = true)
    {
        const string definition =
            "(" +
            "  EmployeeID INT NOT NULL PRIMARY KEY," +
            "  LastName NVARCHAR(20) NOT NULL," +
            "  FirstName NVARCHAR(10) NOT NULL," +
            "  Title NVARCHAR(30) NULL," +
            "  TitleOfCourtesy NVARCHAR(25) NULL," +
            "  BirthDate DATETIME NULL," +
            "  HireDate DATETIME NULL," +
            "  Address NVARCHAR(60) NULL," +
            "  City NVARCHAR(15) NULL," +
            "  Region NVARCHAR(15) NULL," +
            "  PostalCode NVARCHAR(10) NULL," +
            "  Country NVARCHAR(15) NULL," +
            "  HomePhone NVARCHAR(24) NULL," +
            "  Extension NVARCHAR(4) NULL," +
            "  Photo IMAGE NULL," +
            "  Notes NTEXT NULL," +
            "  ReportsTo INT NULL," +
            "  PhotoPath NVARCHAR(255) NULL" +
            ")";
        Table table = new(connection, "Employees", definition);

        if (!seedData)
        {
            return table;
        }

        try
        {
            using SqlCommand command = connection.CreateCommand();
            command.CommandType = CommandType.Text;
            command.CommandText =
                $"INSERT INTO {table.Name} " +
                "(EmployeeID, LastName, FirstName, Title, TitleOfCourtesy, BirthDate, HireDate, " +
                " Address, City, Region, PostalCode, Country, HomePhone, Extension, Photo, Notes, ReportsTo, PhotoPath) " +
                "SELECT EmployeeID, LastName, FirstName, Title, N'Dr.', DATEADD(YEAR, EmployeeID, '19500101'), HireDate, " +
                "       N'1 Test Street', City, Region, N'00000', Country, N'555-0100', N'1000', " +
                "       0x151C2F0002, N'Sample employee notes', ReportsTo, N'employee.bmp' " +
                $"FROM (VALUES" +
                $"  (1, N'Davolio', N'Nancy', N'Sales Representative', '19920501', N'Seattle', N'WA', N'USA', 2)," +
                $"  (2, N'Fuller', N'Andrew', N'Vice President, Sales', '19920814', N'Tacoma', N'WA', N'USA', NULL)," +
                $"  (3, N'Leverling', N'Janet', N'Sales Representative', '19920401', N'Kirkland', N'WA', N'USA', 2)," +
                $"  (4, N'Peacock', N'Margaret', N'Sales Representative', '19930503', N'Redmond', N'WA', N'USA', 2)," +
                $"  (5, N'Buchanan', N'Steven', N'Sales Manager', '19931017', N'London', NULL, N'UK', 2)," +
                $"  (6, N'Suyama', N'Michael', N'Sales Representative', '19931017', N'London', NULL, N'UK', 5)," +
                $"  (7, N'King', N'Robert', N'Sales Representative', '19940102', N'London', NULL, N'UK', 5)," +
                $"  (8, N'Callahan', N'Laura', N'Inside Sales Coordinator', '19940305', N'Seattle', N'WA', N'USA', 2)," +
                $"  (9, N'Dodsworth', N'Anne', N'Sales Representative', '19941115', N'London', NULL, N'UK', 5)" +
                $") AS Employees (EmployeeID, LastName, FirstName, Title, HireDate, City, Region, Country, ReportsTo);";
            command.ExecuteNonQuery();
            return table;
        }
        catch
        {
            table.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates a disposable Orders table with the column types and ordinals used by reader and bulk copy tests.
    /// </summary>
    /// <param name="connection">The connection used to create and seed the table.</param>
    /// <param name="rowCount">The number of sample rows, from zero through one thousand.</param>
    /// <returns>A uniquely named table that the caller must dispose.</returns>
    public static Table CreateNorthwindOrders(SqlConnection connection, int rowCount = 100)
    {
        if (rowCount < 0 || rowCount > 1000)
        {
            throw new ArgumentOutOfRangeException(nameof(rowCount));
        }

        const string tableDefinition =
            "(" +
            "  OrderID INT NOT NULL PRIMARY KEY," +
            "  CustomerID NCHAR(5) NULL," +
            "  EmployeeID INT NULL," +
            "  OrderDate DATETIME NULL," +
            "  RequiredDate DATETIME NULL," +
            "  ShippedDate DATETIME NULL," +
            "  ShipVia INT NULL," +
            "  Freight MONEY NULL," +
            "  ShipName NVARCHAR(40) NULL," +
            "  ShipAddress NVARCHAR(60) NULL," +
            "  ShipCity NVARCHAR(15) NULL," +
            "  ShipRegion NVARCHAR(15) NULL," +
            "  ShipPostalCode NVARCHAR(10) NULL," +
            "  ShipCountry NVARCHAR(15) NULL" +
            ")";
        Table table = new(connection, "Orders", tableDefinition);

        if (rowCount == 0)
        {
            return table;
        }

        try
        {
            const string digits = "(VALUES (0),(1),(2),(3),(4),(5),(6),(7),(8),(9))";
            using SqlCommand command = connection.CreateCommand();
            command.CommandText =
                $"INSERT INTO {table.Name}" +
                $"  SELECT " +
                $"  TOP (@rowCount) 10248 + numbers.n," +     // OrderID
                $"  CASE" +
                $"    WHEN numbers.n % 2 = 0 THEN N'ALFKI'" +
                $"    ELSE N'ANATR'" +
                $"  END, " +                                  // CustomerID
                $"  1," +                                     // EmployeeID
                $"  '19960704'," +                            // OrderDate
                $"  '19960801'," +                            // RequiredDate
                $"  '19960716', " +                           // ShippedDate
                $"  1, " +                                    // ShipVia
                $"  32.38, " +                                // Freight
                $"  N'Sample recipient'," +                   // ShipName
                $"  N'1 Test Street'," +                      // ShipAddress
                $"  N'Reims'," +                              // ShipCity
                $"  CASE" +
                $"    WHEN numbers.n < 5 THEN NULL " +
                $"    ELSE N'Sample region'" +
                $"  END," +                                   // ShipRegion
                $"  N'51100'," +                              // ShipPostalCode
                $"  N'France'" +                              // ShipCountry
                $"  FROM {digits} AS ones(n)" +               // Generates numbers from 1 to whatever row count
                $"    CROSS JOIN {digits} AS tens(n)" +       // was specified in the parameters
                $"    CROSS JOIN {digits} AS hundreds(n)" +
                $"    CROSS APPLY (VALUES (ones.n + 10 * tens.n + 100 * hundreds.n)) AS numbers(n) " +
                $"  ORDER BY numbers.n";
            command.Parameters.Add("@rowCount", SqlDbType.Int).Value = rowCount;

            command.ExecuteNonQuery();
            return table;
        }
        catch
        {
            table.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Deletes all data from the table.
    /// </summary>
    public void DeleteData()
    {
        using SqlCommand deleteCommand = Connection.CreateCommand();
        deleteCommand.CommandType = CommandType.Text;
        deleteCommand.CommandText = $"DELETE FROM {Name}";

        deleteCommand.ExecuteNonQuery();
    }

    /// <summary>
    /// Truncates the table.
    /// </summary>
    public void Truncate()
    {
        using SqlCommand truncateCommand = Connection.CreateCommand();
        truncateCommand.CommandType = CommandType.Text;
        truncateCommand.CommandText = $"TRUNCATE TABLE {Name}";

        truncateCommand.ExecuteNonQuery();
    }

    /// <inheritdoc />
    private static void CreateObject(ConstructionState baseState, string tableDefinition)
    {
        using SqlCommand createCommand = baseState.Connection.CreateCommand();
        createCommand.CommandType = CommandType.Text;
        createCommand.CommandText = $"CREATE TABLE {baseState.EscapedName} {tableDefinition}";

        createCommand.ExecuteNonQuery();
    }

    /// <inheritdoc />
    private static void DropObject(ConstructionState baseState, string _)
    {
        // OBJECT_ID parses multipart names. Pass the quoted name as a parameter so it
        // preserves schema qualification and handles apostrophes in either identifier.
        using SqlCommand dropCommand = baseState.Connection.CreateCommand();
        dropCommand.CommandType = CommandType.Text;
        dropCommand.CommandText =
            $"IF (OBJECT_ID(@name) IS NOT NULL) " +
            $"DROP TABLE {baseState.EscapedName}";
        dropCommand.Parameters.AddWithValue("@name", baseState.EscapedName);

        dropCommand.ExecuteNonQuery();
    }
}
