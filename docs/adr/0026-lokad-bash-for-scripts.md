# ADR-0026: Lokad.Bash runs practice scripts

| | |
|---|---|
| Status | Accepted |
| Date | 2026-12-25 |
| Deciders | Project owner |
| Related | [`eng/packages/README.md`](../../eng/packages/README.md) |

## Context

The simulated shell reads one line at a time and knows a small part of Bash. Scripting tasks need loops, functions,
`case`, `$( )` and arrays, and a script that works on a real server must work here.

## Decision

1. `bash FILE` and `./FILE` on the simulated server run with Lokad.Bash. It only reaches the simulated machine.
2. The prompt, `bash -c` and the scripts inside problems keep the small shell for now.
3. We build the package ourselves so that `pipefail` is off unless asked for, as in Bash.

## Alternatives considered

- **Write our own interpreter.** A large job with many subtle errors.
- **Use the published package.** A wrong script could pass, because `pipefail` cannot be turned off.
- **Rewrite scripts before running them.** Changes line numbers and messages, and is hard to get right.

## Consequences

- One dependency to keep up to date, built by hand until upstream changes.
- Two shells for a while. Moving the prompt to the same engine is later work.

## Verification

`SimScriptFileTests`, and the Native AOT build of Veyra Labs.
