using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using static PicoDB.Constants;

namespace PicoDB.Engine
{
    public partial class PicoEngine
    {
        private IEnumerable<BsonDocument> SysSequences()
        {
            var values = _sequences.ToArray();

            foreach(var value in values)
            {
                yield return new BsonDocument
                {
                    ["collection"] = value.Key,
                    ["value"] = value.Value
                };
            }
        }
    }
}