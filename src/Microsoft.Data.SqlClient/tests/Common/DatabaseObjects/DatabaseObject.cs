// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

public abstract class DatabaseObject : IDisposable
{
    private readonly Action<ConstructionState> _createObject;
    private readonly Action<ConstructionState> _dropObject;

    private bool _isDisposed = false;

    protected DatabaseObject(
        SqlConnection conn,
        string escapedName,
        Action<ConstructionState> createObject,
        Action<ConstructionState> dropObject,
        string? schemaName = null)
    {
        // Store state
        _createObject = createObject;
        _dropObject = dropObject;

        Connection = conn;
        Name = schemaName is null
            ? escapedName
            : $"{NameUtilities.QuoteIdentifier(schemaName)}.{escapedName}";
        UnescapedName = escapedName.Substring(1, escapedName.Length - 2).Replace("]]", "]");

        // Remove any object left behind by an earlier run before creating this one. Best-effort:
        // if it cannot be removed, CREATE will report the collision far more clearly than a drop
        // failure would.
        TryDrop();
        TryCreate();
    }

    /// <summary>
    /// Gets the quoted SQL name of the object, including its schema when specified.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the unquoted, unqualified name of the object.
    /// </summary>
    public string UnescapedName { get; }

    protected SqlConnection Connection { get; }

    /// <remarks>
    /// Idempotent, and never throws. These objects are overwhelmingly consumed via <c>using</c>, so
    /// a throwing <c>Dispose</c> would surface in place of an exception already in flight and
    /// replace a real test failure with a cleanup error — the very "cleanup masks the real failure"
    /// problem these types exist to remove. A drop that cannot be completed is reported by
    /// <see cref="TryDropAfterReconnect"/> instead, which identifies the object and where it lives
    /// so the leak stays actionable without destroying the diagnosis of the failure that caused it.
    /// </remarks>
    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        TryDrop();

        // This explicitly does not drop the wrapped SqlConnection; this is sometimes
        // used in a loop to create multiple UDTs.

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Describes where the object lives, for the leak report.
    /// </summary>
    private string DescribeLocation()
    {
        try
        {
            return $"on data source '{Connection.DataSource}', database '{Connection.Database}'";
        }
        catch (Exception ex)
        {
            return $"on an unknown data source ({ex.GetType().Name} reading the connection)";
        }
    }

    private void EnsureConnectionOpen()
    {
        const int maxWaits = 2;
        int counter = maxWaits;

        if (Connection.State is System.Data.ConnectionState.Closed)
        {
            Connection.Open();
        }

        while (counter-- > 0 && Connection.State is System.Data.ConnectionState.Connecting)
        {
            Thread.Sleep(TimeSpan.FromMilliseconds(80));
        }
    }

    private void TryCreate()
    {
        // Create the object
        try
        {
            EnsureConnectionOpen();

            ConstructionState state = new()
            {
                Connection = Connection,
                EscapedName = Name,
                UnescapedName = UnescapedName
            };
            _createObject(state);
        }
        catch
        {
            // CREATE can fail *after* the server has created the object: a command timeout or a
            // dropped connection reports failure for a statement that may already have committed.
            // Every generated name embeds a GUID, so anything left behind is orphaned forever in
            // the (shared) test database. Unwind through Dispose so that cleanup lives in exactly
            // one place, then let the original failure surface.
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Drops the object, swallowing any failure.
    /// </summary>
    /// <remarks>
    /// The drop is all that stands between a failed run and an object orphaned forever in the
    /// shared test database, so it gets one retry on a healthy connection before giving up. A
    /// failure is never propagated: this runs either during <see cref="Dispose"/> or on a path
    /// already unwinding because of a more interesting failure, and in both cases a cleanup error
    /// must not replace the exception in flight.
    /// </remarks>
    private void TryDrop()
    {
        try
        {
            EnsureConnectionOpen();

            ConstructionState state = new()
            {
                Connection = Connection,
                EscapedName = Name,
                UnescapedName = UnescapedName
            };
            _dropObject(state);
        }
        catch
        {
            try
            {
                TryDropAfterReconnect();
            }
            catch
            {
                // Nothing left to try, and nowhere to report it: even the reporting path failed.
                // Swallowing is the whole point — see the remarks above.
            }
        }
    }

    /// <summary>
    /// Re-attempts the drop on a healthy connection.
    /// </summary>
    /// <returns><c>true</c> if the object was dropped; otherwise <c>false</c>.</returns>
    /// <remarks>
    /// A drop usually fails because <see cref="Connection"/> itself has gone bad: a command timeout
    /// can leave it unusable, and a transport failure kills it outright. Closing and reopening
    /// returns the broken connection to the pool and acquires a healthy one, which is the difference
    /// between a transient blip and an object orphaned forever in the shared test database.
    ///
    /// This deliberately reuses the existing <see cref="SqlConnection"/> rather than constructing a
    /// new one from its connection string: `Persist Security Info` defaults to false, so the password
    /// is no longer readable from <see cref="SqlConnection.ConnectionString"/> once it has been
    /// opened, and a copy would fail to authenticate.
    /// </remarks>
    private bool TryDropAfterReconnect()
    {
        // Captured before the reconnect attempt: once the connection has been closed or disposed
        // these can throw, and this is the only record the leak will leave.
        string location = DescribeLocation();

        try
        {
            Connection.Close();
            Connection.Open();
            ConstructionState state = new()
            {
                Connection = Connection,
                EscapedName = Name,
                UnescapedName = UnescapedName
            };
            _dropObject(state);

            return true;
        }
        catch (Exception ex)
        {
            // This is the last chance to remove the object, and no caller propagates the failure,
            // so this report is the only trace the leak will leave. It names the object *and*
            // where it lives, so a human or agent can drop it manually without having to work out
            // which server and database the run was pointed at.
            Console.WriteLine(
                $"Failed to drop {GetType().Name} '{UnescapedName}' {location}; " +
                $"it may be orphaned. {ex}");

            return false;
        }
    }

    public struct ConstructionState
    {
        public SqlConnection Connection { get; init; }
        public string EscapedName { get; init; }
        public string UnescapedName { get; init; }
    }
}
