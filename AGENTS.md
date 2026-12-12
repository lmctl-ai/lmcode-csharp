# AGENTS.md

lmcode-csharp is a dependency-free .NET 8 (NativeAOT-capable) SDK for embedding lmscript bytecode v6 in C# hosts: typed registry, schema-bound loader, verifier, VM and per-run object context. Namespace `LmCode`.

## Relationships

```repo-map
repo: lmctl-ai/lmcode-csharp
depends_on: lmctl-ai/lmcode, lmctl-ai/lmcode-cpp
dependents: lmctl-ai/lmazure, lmctl-ai/lmcode-csharp-sample, lmctlhq/lmoffice
```

## Start here

Read [durable-memory/index.md](durable-memory/index.md) first (purpose, decisions, build/run/test, gotchas, open items), then README.md.

## Build and test

- `dotnet build -c Release -warnaserror` and `dotnet test` (unit tests in `tests/LmCode.Tests`).
- `dotnet run --project conformance/LmCode.Conformance -- conformance/vectors` runs the shared bytecode conformance vectors.
- `./test.sh` runs the lmscript-driven suite and needs `LMSCRIPT_BIN` (an lmscript binary).
- Pinned corpora (`*-vectors.lock`, `rest-suite.lock`) are refreshed with `scripts/sync-*.sh` as described in durable-memory/update-sample-suite.md; never regenerate expected results by hand.
- Bytecode compatibility is not promised: SDK, compiler and host move together.

## Rules for agents

- Read the durable memory first, then README.md.
- Never commit or print secrets, tokens or credentials.
- Do not edit pinned or vendored files by hand (`*.lock`, vendored SDK/suite copies); refresh them with the repo's sync scripts.
- Do not touch CI workflows unless the task is about CI. Never force-push.
- Keep documentation Markdown only, one h1 per file, no emoji, no transcripts.
