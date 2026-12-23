using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using static LiteDB.AOT.Constants;

namespace LiteDB.AOT
{
    internal enum DocumentScope
    {
        Source,
        Root,
        Current
    }
}
