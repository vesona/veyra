# Packages built here

## Lokad.Bash 0.2.0-veyra.1

The Bash interpreter behind `bash script.sh` on the simulated server. MIT ([LICENSE.lokad.bash.txt](LICENSE.lokad.bash.txt)).

It is [Lokad.Bash](https://github.com/Lokad/Bash) 0.2.0 with one change, `lokad.bash-pipefail.patch`. The published
package always behaves as if `set -o pipefail` were on. Real Bash does not, so a wrong script could pass a task. With
the change `pipefail` is off unless a script turns it on.

To build it again:

```powershell
git clone https://github.com/Lokad/Bash; cd Bash
git checkout 50dd07ac
git apply ..\Veyra\eng\packages\lokad.bash-pipefail.patch
dotnet pack src/Lokad.Bash/Lokad.Bash.csproj -c Release -p:TargetFrameworks=net11.0 -p:Version=0.2.0-veyra.1 -o out
```

A new build has a new hash, so update `packages.lock.json` with it. Drop this folder for the published package once it
makes `pipefail` optional.

The library's own tests, on net11.0: 15 of 21,349 fail with the change. 3 of those fail without it too. The other 12
expect `pipefail` to be impossible to turn off.
