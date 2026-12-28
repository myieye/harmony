# plants the mutants into a clean throwaway worktree and builds it
export PATH=/root/.dotnet:$PATH DOTNET_ROOT=/root/.dotnet TZ=Europe/Vienna
R=/home/user/wt-hmut; cd $R; git checkout -q -- . ; python3 /home/user/wt-h16/lab-notes/harmony-mutation/plant.py $R
cp /home/user/wt-h16/lab-notes/harmony-mutation/*Fuzz*.cs $R/src/SIL.Harmony.Tests/ 2>/dev/null
timeout 600 dotnet build src/SIL.Harmony.Tests -c Release -m:3 -p:TreatWarningsAsErrors=false -p:EnforceCodeStyleInBuild=false -p:RunAnalyzers=false -clp:ErrorsOnly 2>&1 | grep -E "error|Elapsed" | sort -u | sed 's/\[\/.*//' | head -30
