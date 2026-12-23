using System;
using System.Collections.Generic;
using System.IO;
using LiteDB.AOT.Engine;

namespace LiteDB.AOT
{
    /// <summary>
    /// File storage metadata compatible with LiteDB v5 LiteFileInfo on disk. Operations are pure BsonDocument-based (zero reflection).
    /// </summary>
    public sealed class NanoFileInfo
    {
        public BsonValue Id { get; set; }
        public string Filename { get; set; } = "";
        public string MimeType { get; set; } = "";
        public long Length { get; set; }
        public int Chunks { get; set; }
        public DateTime UploadDate { get; set; }
        public BsonDocument Metadata { get; set; } = new BsonDocument();

        internal BsonDocument ToDocument() => new BsonDocument
        {
            ["_id"] = Id,
            ["filename"] = Filename,
            ["mimeType"] = string.IsNullOrEmpty(MimeType) ? BsonValue.Null : new BsonValue(MimeType),
            ["length"] = Length,
            ["chunks"] = Chunks,
            ["uploadDate"] = UploadDate,
            ["metadata"] = Metadata ?? new BsonDocument()
        };

        internal static NanoFileInfo FromDocument(BsonDocument d)
        {
            if (d == null) return null;
            return new NanoFileInfo
            {
                Id = d["_id"],
                Filename = d["filename"].IsString ? d["filename"].AsString : "",
                MimeType = d["mimeType"].IsString ? d["mimeType"].AsString : "",
                Length = d["length"].IsNumber ? d["length"].AsInt64 : 0,
                Chunks = d["chunks"].IsNumber ? d["chunks"].AsInt32 : 0,
                UploadDate = d["uploadDate"].IsDateTime ? d["uploadDate"].AsDateTime : default,
                Metadata = d["metadata"].AsDocument ?? new BsonDocument()
            };
        }
    }

    /// <summary>
    /// AOT FileStorage facade over engine collections using the same metadata/chunk schema as LiteDB v5 LiteStorage.
    /// </summary>
    public sealed class NanoFileStorage
    {
        public const int MaxChunkSize = 255 * 1024;

        private readonly ILiteEngine _engine;
        private readonly string _filesName;
        private readonly string _chunksName;

        internal NanoFileStorage(ILiteEngine engine, string filesCollection, string chunksCollection)
        {
            _engine = engine;
            _filesName = filesCollection;
            _chunksName = chunksCollection;
        }

        public NanoFileInfo Upload(string filename, Stream stream, BsonDocument metadata = null, string mimeType = null)
        {
            if (string.IsNullOrWhiteSpace(filename)) throw new ArgumentNullException(nameof(filename));
            return Upload(BsonValueHelper.ToBsonValue(filename), filename, stream, metadata, mimeType);
        }

        public NanoFileInfo Upload(BsonValue id, string filename, Stream stream, BsonDocument metadata = null, string mimeType = null)
        {
            if (id == null || id.IsNull) throw new ArgumentNullException(nameof(id));
            if (stream == null) throw new ArgumentNullException(nameof(stream));

            Delete(id); // overwrite if exists (matching upstream LiteStorage overwrite semantics via chunks cleanup)

            var info = new NanoFileInfo
            {
                Id = id,
                Filename = filename,
                MimeType = mimeType ?? MimeTypeConverter.GetMimeType(Path.GetExtension(filename)),
                UploadDate = DateTime.Now,
                Metadata = metadata ?? new BsonDocument()
            };

            var buffer = new byte[MaxChunkSize];
            long total = 0;
            int n = 0;
            int read;

            _engine.BeginTrans();
            try
            {
                while ((read = stream.Read(buffer, 0, MaxChunkSize)) > 0)
                {
                    var data = new byte[read];
                    Buffer.BlockCopy(buffer, 0, data, 0, read);
                    var chunk = new BsonDocument
                    {
                        ["_id"] = new BsonDocument { ["f"] = id, ["n"] = n++ },
                        ["data"] = data
                    };
                    _engine.Insert(_chunksName, new[] { chunk }, BsonAutoId.ObjectId);
                    total += read;
                }

                info.Length = total;
                info.Chunks = n;
                _engine.Upsert(_filesName, new[] { info.ToDocument() }, BsonAutoId.ObjectId);
                _engine.Commit();
            }
            catch
            {
                _engine.Rollback();
                throw;
            }

            return info;
        }

        public NanoFileInfo Upload(string id, string filename, string filePath)
        {
            using (var fs = File.OpenRead(filePath)) return Upload(BsonValueHelper.ToBsonValue(id), filename, fs);
        }

        public NanoFileInfo FindById(BsonValue id)
        {
            if (id == null) return null;
            var q = new global::LiteDB.AOT.Query { Select = "$", Limit = 1 };
            q.Where.Add(BsonExpression.Create("$._id = @0", new BsonDocument { ["0"] = id }));
            using (var r = _engine.Query(_filesName, q))
            {
                return r.Read() ? NanoFileInfo.FromDocument(r.Current.AsDocument) : null;
            }
        }

        public NanoFileInfo FindById(string id) => FindById(BsonValueHelper.ToBsonValue(id));

        public List<NanoFileInfo> FindAll()
        {
            var list = new List<NanoFileInfo>();
            using (var r = _engine.Query(_filesName, new global::LiteDB.AOT.Query { Select = "$" }))
            {
                while (r.Read()) list.Add(NanoFileInfo.FromDocument(r.Current.AsDocument));
            }
            return list;
        }

        public long OpenRead(BsonValue id, Stream destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            var info = FindById(id);
            if (info == null) return 0;

            long written = 0;
            for (var n = 0; n < info.Chunks; n++)
            {
                var q = new global::LiteDB.AOT.Query { Select = "$", Limit = 1 };
                q.Where.Add(BsonExpression.Create("$._id = { f: @0, n: @1 }", new BsonDocument
                {
                    ["0"] = id,
                    ["1"] = n
                }));
                using (var r = _engine.Query(_chunksName, q))
                {
                    if (!r.Read()) break;
                    var bytes = r.Current.AsDocument["data"].AsBinary;
                    destination.Write(bytes, 0, bytes.Length);
                    written += bytes.Length;
                }
            }
            return written;
        }

        public byte[] ReadAllBytes(BsonValue id)
        {
            using (var ms = new MemoryStream())
            {
                OpenRead(id, ms);
                return ms.ToArray();
            }
        }

        public byte[] ReadAllBytes(string id) => ReadAllBytes(BsonValueHelper.ToBsonValue(id));

        public bool SaveAs(BsonValue id, string filePath)
        {
            using (var fs = File.Create(filePath))
            {
                return OpenRead(id, fs) > 0;
            }
        }

        public bool Delete(BsonValue id)
        {
            if (id == null) return false;
            var removed = _engine.Delete(_filesName, new[] { id }) > 0;

            // Chunk primary key is the compound document { f: fileId, n: chunkIndex }; delete by its f sub-field.
            _engine.DeleteMany(_chunksName, BsonExpression.Create("$._id.f = @0", new BsonDocument { ["0"] = id }));
            return removed;
        }

        public bool Delete(string id) => Delete(BsonValueHelper.ToBsonValue(id));
    }
}
