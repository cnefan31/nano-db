using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using static LiteDB.AOT.Constants;

namespace LiteDB.AOT.Engine
{
    internal enum TransactionState
    {
        Active,
        Committed,
        Aborted,
        Disposed
    }
}