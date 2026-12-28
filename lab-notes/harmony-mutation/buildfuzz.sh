# fz.sh TREE: build TREE's tests with the fuzz
export PATH=/root/.dotnet:$PATH DOTNET_ROOT=/root/.dotnet TZ=Europe/Vienna
cp /home/user/wt-h16/lab-notes/harmony-mutation/HistoryFuzzTests.cs $1/src/SIL.Harmony.Tests/; cd $1
timeout 600 dotnet build src/SIL.Harmony.Tests -c Release -m:2 -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:RunAnalyzers=false -clp:ErrorsOnly 2>&1 | grep -E "error|Elapsed" | sort -u | sed 's/\[\/.*//' | head -30
