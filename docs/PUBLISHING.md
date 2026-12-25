# 发布流程（NuGet 受信任发布 / OIDC）

本仓库发布两个同版本号的包：

| 包 ID | 说明 |
|---|---|
| `PicoDB` | 核心包。内含 `lib/net10.0/PicoDB.dll` 与 `analyzers/dotnet/cs/PicoDB.Generators.dll`（源生成器自动随包附带），零 NuGet 依赖 |
| `PicoDB.Compat` | 可选 JIT LINQ 桥接包（依赖同版本 `PicoDB`），不进入 AOT 核心 |

版本号来自 tag（`v0.1.4` → `0.1.4`），必须在 `src/PicoDB/PicoDB.csproj` 与
`src/PicoDB.Compat/PicoDB.Compat.csproj` 的 `<Version>` 中一致——`release.yml` 会核对，不一致直接失败。

## 一、一次性准备（已经做过，换机器/换仓库时照做）

### 1. 创建 GitHub Environment 并写入 NuGet 用户名

```bash
gh api -X PUT repos/cnefan31/nano-db/environments/release
gh secret set NUGET_USER --env release --body "cnefan31" -R cnefan31/nano-db
```

`release.yml` 的 `environment: name: release` 与这里的 environment 名必须完全一致；
`NUGET_USER` 必须建在 **environment 级**（不是仓库级），值就是 nuget.org 的 profile 名。

### 2. 在 nuget.org 配置受信任发布策略

打开 <https://www.nuget.org/account/trustedpublishing>，新增一条策略：

| 字段 | 值 |
|---|---|
| Repository Owner | `cnefan31` |
| Repository | `nano-db` ← **仓库名，不是包名** |
| Workflow File | `release.yml` ← **只填文件名，不带路径** |
| Environment | `release` |

三项任一不符，OIDC 令牌缺少对应声明，令牌交换会报 401。`PicoDB` 与 `PicoDB.Compat`
由同一个 workflow 推送，一条策略即可覆盖（该策略不区分包名，取决于账号策略的粒度；
若 nuget.org 要求逐包授权，则为两个包各建一条指向同一 workflow 的策略）。

> 仓库里没有、也不应存放任何长期 NuGet API Key。

## 二、发版前先演练（推荐）

```bash
gh workflow run release.yml -f dry_run=true -f version=0.1.4 -R cnefan31/nano-db
gh run watch
```

演练会走完：版本校验 → 还原 → 构建（警告视为错误）→ 四套测试 → 严格 NativeAOT smoke 实际执行 →
打包 → 包内容校验；**只跳过** OIDC 换 key 与 `nuget push`。

## 三、发布一个版本

```bash
# 1. main 干净、CI 绿
git status && gh run list --limit 3

# 2. 打 tag 并推送（触发 release.yml）
git tag -a v0.1.4 -m "PicoDB v0.1.4"
git push origin v0.1.4
```

workflow 自动执行：版本推导 → csproj 版本核对 → 构建 → 测试 → AOT smoke → 打包 →
包内容校验 → OIDC 换临时 API Key → 推送两个 nupkg → 创建 GitHub Release。

## 四、验证发布成功

```bash
# 1. 网页（上架后可见）
open https://www.nuget.org/packages/PicoDB

# 2. flatcontainer 索引（约 2–6 分钟延迟，需轮询）
curl -s -o /dev/null -w '%{http_code}\n' https://api.nuget.org/v3-flatcontainer/picodb/index.json

# 3. 真装一次（必须是干净工程 + nuget.org 源）
mkdir -p /tmp/pico-verify && cd /tmp/pico-verify
dotnet new console -o probe && cd probe
dotnet add package PicoDB --version 0.1.4
dotnet build
```

只看到 workflow 绿不算发布成功——必须能从官方源安装并把 `PublishAot=true` 的消费工程编出来。

## 五、常见失败与排查

| 症状 | 原因 | 处理 |
|---|---|---|
| 令牌交换 401 | 策略里 Repository / Workflow / Environment 与实际不符 | 按 §一.2 的三项逐字段核对；Environment 留空则删掉 workflow 里的 `environment:` |
| 令牌交换 401 | job 未声明 `environment: release` | job 级必须有同名 environment |
| `NUGET_USER` 为空 | secret 建在仓库级而 job 用 environment 级（或反之） | `gh secret list -R cnefan31/nano-db --env release` |
| 「csproj 版本与发布版本不一致」 | 忘了改 `<Version>` 或只改了其中一个包 | 两个 csproj 同步升版本后重打 tag（**不要**把已推的 tag 挪来挪去） |
| 包内容校验失败 | 核心包出现 `<dependency>` | 检查 csproj 是否被误加 `PackageReference`；核心包必须零依赖 |
| `--skip-duplicate` 后报 Conflict | 版本号已存在 | NuGet 不允许覆盖同版本，升版本重发 |
| AOT smoke 失败 | 新代码引入反射/动态代码 | 看 IL2026/IL3050/IL2xxx，改源生成或静态分派 |
| flatcontainer 仍 404 | 索引同步延迟 | 轮询 2–6 分钟，别一次查不到就判失败 |

## 六、版本号规则

语义化版本 `MAJOR.MINOR.PATCH`，可选 `-beta.1` / `-preview.1` 后缀。
破坏性变更升 MAJOR（本仓库 0.x 阶段：映射语义变更升 MINOR），修复升 PATCH。
