// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.Data.SqlClient.TestCommon.DatabaseObjects;

public abstract class DatabaseObject<TExtendedState> : DatabaseObject
{
    protected delegate void ConstructionAction(ConstructionState baseState, TExtendedState extendedState);

    protected DatabaseObject(
        SqlConnection conn,
        string escapedName,
        ConstructionAction createObject,
        ConstructionAction dropObject,
        TExtendedState extendedState,
        string? schemaName = null)
        : base(conn, escapedName, s => createObject(s, extendedState), s => dropObject(s, extendedState), schemaName)
    {
        ExtendedState = extendedState;
    }

    protected TExtendedState ExtendedState { get; }
}
