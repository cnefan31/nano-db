using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using static PicoDB.Constants;

namespace PicoDB.Engine
{
    internal enum TransactionState
    {
        Active,
        Committed,
        Aborted,
        Disposed
    }
}