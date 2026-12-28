# fuzz.sh TREE OUT FIRST SEEDS [JOB]
export PATH=/root/.dotnet:$PATH DOTNET_ROOT=/root/.dotnet TZ=Europe/Vienna
OUT=$2 FIRST=$3 FUZZ=$4; [ -n "$5" ] && export JOB=$5; export OUT FIRST FUZZ
cd /tmp/x/hm; timeout ${LIMIT:-560} $1/src/artifacts/bin/SIL.Harmony.Tests/release/SIL.Harmony.Tests --no-progress --no-ansi --filter-method '*HistoryFuzzTests.Random' 2>&1 | grep -E "^failed|  failed|rror" | head
