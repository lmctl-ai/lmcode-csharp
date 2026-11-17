# Standard REST Endpoints & Stateless CLI Interfaces (`lmcode_std_v3` 226 Signatures)

## Summary

`lmcode-csharp` implements the expanded `lmcode_std_v3` 226-signature standard catalog and `lmcode_std_rest_v1` controller parity with `lmcode-cpp`, `lmcode-rust`, `lmcode-go`, and `lmcode-js`:

1. **Standard Catalog (`src/LmCode/Stdlib/StandardCatalog.cs`, `src/LmCode/Rest/RestCatalog.cs`)**:
   - `StandardCatalog.RegisterStd(registry)` installs all 226 canonical signatures from `std/lmcode-std.schema.json`, including `rest_config(string, string) -> void`, `rest_route(string, string, string) -> void`, `rest_serve() -> void`, `rest_stop() -> void`, `rest_cli(StrList) -> string`, and the 15 `RestExchange` methods.
   - `RestCatalog.RegisterRest(registry, options)` uses compatibility registration to re-bind those 20 signatures to a dedicated `RestController` without introducing non-standard host signatures or overriding conflicting opt-out host declarations.
2. **Annotated Standard Interfaces (`src/LmCode/Rest/RestController.cs`, `src/LmCode/Rest/Router.cs`)**:
   - Supports `RestGet`, `RestPost`, `RestPut`, `RestDelete`, `RestPatch`, `RestHead`, `RestOptions`, `RestHandler`, `CliCommand`, and `CliOption`.
   - Route templates accept both `{param}` / `{rest...}` and `:param` / `:rest...` placeholders.
   - `rest_config("prefix", "/api")` and `rest_config("max_body_bytes", "...")` configure auto-route prefixing and body limits before `rest_serve()`.
   - `rest_cli(argv)` dispatches stateless CLI invocations across `CliOption`, `CliCommand`, and REST routes using `Program.CallIsolated()` so nested entry invocations inside an active run do not trip the top-level re-entrancy guard or invalidate active collection handles.

## Verification

- `lmscript test.lms`: `scripts/sync-std.sh --verify`, `scripts/sync-rest.sh --verify`, `dotnet build -c Release -warnaserror`, `dotnet test` (478 unit tests + 25 REST checks + 39 in-memory & 39 child-process stdio REST conformance checks), `check-return-controls.py`, `check-invocation-controls.py`, 410 core vectors, 271 stdlib vectors, `RuleEntries`, and `Greeter`.
