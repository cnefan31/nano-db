# Derivative Notice

**PicoDB** (repository `cnefan31/nano-db`; earlier names: design working title "NanoDB", v0.1.0–v0.1.2 package id `LiteDB.AOT`) is an
**independent derivative implementation** of [LiteDB](https://github.com/mbdavid/LiteDB) v5.0.21 (MIT License).
It is **not** an official LiteDB release, is not endorsed by Mauricio David or the LiteDB project, and is
not affiliated with the unrelated `NanoDb` package (ZenProgramming.it) on NuGet.

- Original LiteDB copyright (c) 2014-2024 Mauricio David is preserved in `LICENSE` and `LICENSE-LiteDB`.
- Storage engine (`src/PicoDB/Engine`), BSON document/value types and binary/JSON serialization are
  preserved from upstream with only namespace changes and an equivalent PBKDF2 API update for .NET 10 (`SYSLIB0060`).
- Reflection-based mapping (`BsonMapper`/`EntityMapper`/`Reflection`/LINQ Visitor) is removed and replaced by
  a Roslyn incremental source generator (`PicoDB.Generators`).
- BSON expression evaluation is reimplemented as a pure C# AST interpreter with a static function dispatch table
  (no `Expression.Compile`, no `MethodInfo.Invoke`, no `Reflection.Emit`).
