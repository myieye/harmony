# prove.sh "ids" filter... : each mutant against the given test methods, in the tree with the new tests
export PATH=/root/.dotnet:$PATH DOTNET_ROOT=/root/.dotnet TZ=Europe/Vienna; ids=$1; shift
for i in $ids; do echo "== $i $(MUT=$i timeout 200 /home/user/wt-hmut2/src/artifacts/bin/SIL.Harmony.Tests/release/SIL.Harmony.Tests --no-progress --no-ansi --filter-method "$@" 2>&1 | grep -E "^failed|^  (total|failed):" | cut -c1-150 | sort -u | head -5 | tr '\n' ' ')"; done
