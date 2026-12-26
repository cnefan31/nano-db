using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using NanoHttp.Http;
using NanoHttp.Server;
using NanoHttp.Server.Http;
using PicoDB;

namespace PicoDB.RestServer
{
    // ---- AOT 友好的 JSON：全部走源生成，运行时零反射 ----
    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(ItemDto))]
    [JsonSerializable(typeof(ItemListDto))]
    [JsonSerializable(typeof(BatchInDto))]
    [JsonSerializable(typeof(BatchOutDto))]
    [JsonSerializable(typeof(ErrorDto))]
    [JsonSerializable(typeof(StatsDto))]
    [JsonSerializable(typeof(HealthDto))]
    [JsonSerializable(typeof(IdListDto))]
    public partial class ApiJson : JsonSerializerContext
    {
    }

    /// <summary>对外 DTO（Id 用 int 自增）。</summary>
    public sealed class ItemDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = "";
        public int Age { get; set; }
        public string Category { get; set; } = "";
        public string Payload { get; set; } = "";
    }

    public sealed class ItemListDto
    {
        public int Total { get; set; }
        public int Count { get; set; }
        public ItemDto[] Items { get; set; } = Array.Empty<ItemDto>();
    }

    public sealed class BatchInDto
    {
        public ItemDto[] Items { get; set; } = Array.Empty<ItemDto>();
    }

    public sealed class BatchOutDto
    {
        public int Inserted { get; set; }
    }

    public sealed class ErrorDto
    {
        public string Error { get; set; } = "";
    }

    public sealed class StatsDto
    {
        public long Count { get; set; }
    }

    public sealed class IdListDto
    {
        public int[] Ids { get; set; } = Array.Empty<int>();
    }

    public sealed class HealthDto
    {
        public string Status { get; set; } = "ok";
        public bool Aot { get; set; }
        public long Items { get; set; }
    }

    /// <summary>
    /// PicoDB.RestServer：NanoHttp.Server（Socket + Kestrel 移植解析，零反射）+ PicoDB（源生成映射，NativeAOT）
    /// 组成的 REST 后端。全部端点 + hey 压测脚本见 README.md。
    ///
    /// 用法：
    ///   dotnet run -c Release -- --port 8090 --db /tmp/picodb-rest.db --seed 10000
    ///   ./PicoDB.RestServer --port 8090 --db /tmp/picodb-rest.db --seed 10000
    ///
    /// 端点：
    ///   GET    /api/health           健康检查（免鉴权）
    ///   GET    /api/items/{id}       按 Id 点查
    ///   GET    /api/items            列表：?age=30 或 ?minAge=20&maxAge=40&limit=100&orderBy=Name&desc=1
    ///   POST   /api/items            新建（返回 201 + 新 Id）
    ///   PUT    /api/items/{id}       全量更新（不存在回 404）
    ///   DELETE /api/items/{id}       删除（不存在回 404）
    ///   POST   /api/items/batch      批量插入（body: {"items":[...]}）
    ///   GET    /api/stats            当前行数
    ///   POST   /api/stats/reload     清空并重新建索引
    /// </summary>
    public static class Program
    {
        private const int DefaultPort = 8090;
        private const int DefaultSeed = 10000;

        private static PicoDatabase _db;
        private static PicoCollection<Item> _items;
        private static volatile bool _aot;

        public static async Task<int> Main(string[] args)
        {
            var opt = ParseArgs(args);
            string host = opt.Get("host", "127.0.0.1");
            int port = opt.GetInt("port", DefaultPort);
            string dbPath = opt.Get("db", Path.Combine(Path.GetTempPath(), "picodb-rest.db"));
            int seed = opt.GetInt("seed", DefaultSeed);
            bool disableAccessLog = opt.GetBool("no-accesslog", false);

            // True only in a PublishAot binary: the JIT launch keeps dynamic code compiled.
            _aot = !System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeCompiled;

            // ---- 数据库：打开 + 自动建索引（来自 [Index]）+ 可选种子数据 ----
            _db = new PicoDatabase(dbPath);
            _items = _db.Collection(ItemSchema.Instance);
            long existing = _items.Count();
            if (existing == 0 && seed > 0)
            {
                Seed(seed);
                existing = _items.Count();
            }
            Console.WriteLine($"[rest] db={dbPath} items={existing} aot={_aot}");

            // ---- HTTP 服务器 ----
            await using var server = new NanoWebServer();
            server.AccessLog.Enabled = !disableAccessLog;
            if (disableAccessLog) server.AccessLog.ExcludedPaths.Add("/api/items/*");
            server.Logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;

            // health 不查库（纯 HTTP 基线），全表计数走 /api/stats
            server.MapGet("/api/health", (req, res) =>
                res.WriteJsonAsync("{\"status\":\"ok\",\"aot\":" + (_aot ? "true" : "false") + "}"));

            server.MapGet("/api/items/*", (req, res) =>
            {
                string seg = LastSegment(req.Path);
                if (!int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    return res.WriteJsonAsync("{\"error\":\"invalid id\"}", 400);
                var item = _items.FindById(id);
                if (item == null) return res.WriteErrorAsync(404, "not found");
                return res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(ToDto(item), ApiJson.Default.ItemDto));
            });

            server.MapGet("/api/items", (req, res) =>
            {
                string ageRaw = req.GetQuery("age");
                string minRaw = req.GetQuery("minAge");
                string maxRaw = req.GetQuery("maxAge");
                int limit = 100;
                string limitRaw = req.GetQuery("limit");
                if (!string.IsNullOrEmpty(limitRaw) && int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int lim)) limit = lim;
                if (limit < 1) limit = 1;
                if (limit > 1000) limit = 1000;

                PicoQuery q = null;
                if (!string.IsNullOrEmpty(ageRaw) && int.TryParse(ageRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int age))
                    q = Query.Eq("Age", age);
                else
                {
                    int? min = int.TryParse(minRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mn) ? mn : (int?)null;
                    int? max = int.TryParse(maxRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mx) ? mx : (int?)null;
                    if (min.HasValue && max.HasValue) q = Query.BetweenValues("Age", min.Value, max.Value);
                    else if (min.HasValue) q = Query.Gte("Age", min.Value);
                    else if (max.HasValue) q = Query.Lte("Age", max.Value);
                }

                var find = q == null ? _items.Find() : _items.Find(q);
                string orderBy = req.GetQuery("orderBy");
                if (!string.IsNullOrEmpty(orderBy))
                {
                    string descRaw = req.GetQuery("desc") ?? "";
                    bool desc = descRaw == "1" || string.Equals(descRaw, "true", StringComparison.OrdinalIgnoreCase);
                    find = desc ? find.OrderByDescending(orderBy) : find.OrderBy(orderBy);
                }
                var list = find.Take(limit).ToList();
                // 不在每次列表请求里跑 COUNT(*) 全表扫描：列表只返回本页 Count，全表计数走 /api/stats
                var dto = new ItemListDto { Count = list.Count, Items = ToDtoArray(list) };
                return res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(dto, ApiJson.Default.ItemListDto));
            });

            server.MapPost("/api/items", async (req, res) =>
            {
                string raw = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
                ItemDto dto;
                try { dto = System.Text.Json.JsonSerializer.Deserialize(raw, ApiJson.Default.ItemDto); }
                catch (System.Text.Json.JsonException) { await res.WriteErrorAsync(400, "invalid json body").ConfigureAwait(false); return; }
                dto ??= new ItemDto();
                if (string.IsNullOrEmpty(dto.Name)) { await res.WriteErrorAsync(400, "name required").ConfigureAwait(false); return; }
                if (dto.Age < 0 || dto.Age > 150) { await res.WriteErrorAsync(400, "age out of range").ConfigureAwait(false); return; }
                var entity = ToEntity(dto, 0);
                var id = _items.Insert(entity);
                dto.Id = id.AsInt32;
                await res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(dto, ApiJson.Default.ItemDto), 201).ConfigureAwait(false);
            });

            server.MapPut("/api/items/*", async (req, res) =>
            {
                string seg = LastSegment(req.Path);
                if (!int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                {
                    await res.WriteJsonAsync("{\"error\":\"invalid id\"}", 400).ConfigureAwait(false); return;
                }
                string raw = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
                ItemDto dto;
                try { dto = System.Text.Json.JsonSerializer.Deserialize(raw, ApiJson.Default.ItemDto); }
                catch (System.Text.Json.JsonException) { await res.WriteErrorAsync(400, "invalid json body").ConfigureAwait(false); return; }
                dto ??= new ItemDto();
                if (string.IsNullOrEmpty(dto.Name)) { await res.WriteErrorAsync(400, "name required").ConfigureAwait(false); return; }
                if (dto.Age < 0 || dto.Age > 150) { await res.WriteErrorAsync(400, "age out of range").ConfigureAwait(false); return; }
                if (_items.FindById(id) == null) { await res.WriteErrorAsync(404, "not found").ConfigureAwait(false); return; }
                var entity = ToEntity(dto, id);
                bool ok = _items.Update(entity);
                if (!ok) { await res.WriteErrorAsync(404, "not found").ConfigureAwait(false); return; }
                await res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(ToDto(entity), ApiJson.Default.ItemDto)).ConfigureAwait(false);
            });

            server.MapDelete("/api/items/*", (req, res) =>
            {
                string seg = LastSegment(req.Path);
                if (!int.TryParse(seg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    return res.WriteJsonAsync("{\"error\":\"invalid id\"}", 400);
                if (!_items.Delete(id)) return res.WriteErrorAsync(404, "not found");
                return res.WriteNoContentAsync();
            });

            server.MapPost("/api/items/batch", async (req, res) =>
            {
                string raw = await req.ReadBodyAsStringAsync().ConfigureAwait(false);
                BatchInDto batch;
                try { batch = System.Text.Json.JsonSerializer.Deserialize(raw, ApiJson.Default.BatchInDto); }
                catch (System.Text.Json.JsonException) { await res.WriteErrorAsync(400, "invalid json body").ConfigureAwait(false); return; }
                if (batch?.Items == null || batch.Items.Length == 0) { await res.WriteErrorAsync(400, "items required").ConfigureAwait(false); return; }
                if (batch.Items.Length > 10000) { await res.WriteErrorAsync(400, "too many items (max 10000)").ConfigureAwait(false); return; }
                var entities = new List<Item>(batch.Items.Length);
                foreach (var d in batch.Items) entities.Add(ToEntity(d, 0));
                int inserted = _items.Insert(entities);
                await res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(new BatchOutDto { Inserted = inserted }, ApiJson.Default.BatchOutDto), 201).ConfigureAwait(false);
            });

            // 压测辅助：预建 N 条并返回它们的真实自增 Id，供压测客户端做「真删除」（避免删已删掉的 id 变成 404）。
            server.MapGet("/api/bench/prepare", (req, res) =>
            {
                int n = 20000;
                string nRaw = req.GetQuery("count");
                if (!string.IsNullOrEmpty(nRaw) && int.TryParse(nRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed > 0)
                    n = Math.Min(parsed, 200000);
                var list = new List<Item>(n);
                for (int i = 0; i < n; i++)
                    list.Add(new Item { Name = "pre", Age = 25, Category = "pre", CreatedAt = DateTime.UtcNow, Payload = "p" });
                _items.InsertBulk(list, 1000);
                var ids = new int[list.Count];
                for (int i = 0; i < list.Count; i++) ids[i] = list[i].Id;
                return res.WriteJsonAsync(System.Text.Json.JsonSerializer.Serialize(new IdListDto { Ids = ids }, ApiJson.Default.IdListDto));
            });

            server.MapGet("/api/stats", (req, res) =>
                res.WriteJsonAsync("{\"count\":" + _items.Count().ToString(CultureInfo.InvariantCulture) + "}"));

            server.Listen(host, port);
            await server.StartAsync().ConfigureAwait(false);
            Console.WriteLine($"[rest] listening on {server.Prefix}");

            var quit = new TaskCompletionSource<bool>();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.TrySetResult(true); };
            AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.TrySetResult(true);
            await quit.Task.ConfigureAwait(false);

            await server.StopAsync().ConfigureAwait(false);
            _db.Dispose();
            Console.WriteLine("[rest] stopped");
            return 0;
        }

        private static void Seed(int n)
        {
            var rng = new Random(42);
            var cats = new[] { "alpha", "beta", "gamma", "delta", "epsilon" };
            var baseTime = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var list = new List<Item>(n);
            for (int i = 1; i <= n; i++)
            {
                list.Add(new Item
                {
                    Id = i,
                    Name = "item-" + i.ToString(CultureInfo.InvariantCulture),
                    Age = rng.Next(18, 81),
                    Category = cats[i % cats.Length],
                    CreatedAt = baseTime.AddMinutes(rng.Next(0, 500000)),
                    Payload = "payload-" + i.ToString(CultureInfo.InvariantCulture)
                });
            }
            _items.Insert(list);
        }

        private static Item ToEntity(ItemDto d, int id) => new Item
        {
            Id = id,
            Name = d.Name ?? "",
            Age = d.Age,
            Category = d.Category ?? "",
            CreatedAt = DateTime.UtcNow,
            Payload = d.Payload ?? ""
        };

        private static ItemDto ToDto(Item e) => new ItemDto
        {
            Id = e.Id, Name = e.Name, Age = e.Age, Category = e.Category, Payload = e.Payload
        };

        private static ItemDto[] ToDtoArray(List<Item> list)
        {
            var arr = new ItemDto[list.Count];
            for (int i = 0; i < arr.Length; i++) arr[i] = ToDto(list[i]);
            return arr;
        }

        private static string LastSegment(string path)
        {
            if (string.IsNullOrEmpty(path)) return string.Empty;
            string trimmed = path.TrimEnd('/');
            int i = trimmed.LastIndexOf('/');
            return i < 0 ? string.Empty : trimmed[(i + 1)..];
        }

        private sealed class ArgMap
        {
            private readonly Dictionary<string, string> _kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public ArgMap(string[] args)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i].StartsWith("--", StringComparison.Ordinal))
                    {
                        string key = args[i].Substring(2);
                        if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) { _kv[key] = args[i + 1]; i++; }
                        else _kv[key] = "true";
                    }
                }
            }
            public string Get(string k, string def) => _kv.TryGetValue(k, out var v) ? v : def;
            public int GetInt(string k, int def) => int.TryParse(Get(k, def.ToString(CultureInfo.InvariantCulture)), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : def;
            public bool GetBool(string k, bool def) => bool.TryParse(Get(k, def.ToString()), out var v) ? v : def;
        }

        private static ArgMap ParseArgs(string[] args) => new ArgMap(args);
    }
}
