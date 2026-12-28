"""plant.py ROOT: plants all of muts.py into ROOT/src, writes muts.map (id: file, old, new)"""
import re,json,sys,os
D=os.path.dirname(os.path.abspath(__file__)); exec(open(D+'/muts.py').read()); root=sys.argv[1]+'/src/'; mp={}; bad=0
for f,no,items in MUTS:
    p=root+f; s=open(p,encoding='utf-8-sig').read(); n=no*1000
    for old,new in items:
        c=s.count(old)
        if c!=1: print('!!',c,f,repr(old[:120])); bad+=1; continue
        out=''
        for part in re.split('(§)',new):
            if part=='§': n+=1; mp[n]=[f.split('/')[-1],old[:200],new[:400],new[:new.find('§')].count('§')]; out+=f'SIL.Harmony.Core.M.Is({n})'
            else: out+=part
        s=s.replace(old,out)
    open(p,'w').write(s)
open(root+'SIL.Harmony.Core/M.cs','w').write('''namespace SIL.Harmony.Core;
public static class M
{
    public static int Current = int.TryParse(System.Environment.GetEnvironmentVariable("MUT"), out var v) ? v : 0;
    public static bool Log;
    public static readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> Hits = new();
    public static bool Is(int n)
    {
        if (Log) Hits.TryAdd(n, true);
        return Current == n;
    }
}
''')
open(root+'SIL.Harmony.Tests/Cov.cs','w').write('''using System.Reflection;
using Xunit.v3;
[assembly: SIL.Harmony.Tests.Cov]
namespace SIL.Harmony.Tests;
public class CovAttribute : BeforeAfterTestAttribute
{
    private static readonly string? File = Environment.GetEnvironmentVariable("COVLOG");
    static CovAttribute() { M.Log = File is not null; }
    private static long _start;
    public override void Before(MethodInfo methodUnderTest, IXunitTest test) => _start = System.Diagnostics.Stopwatch.GetTimestamp();
    public override void After(MethodInfo methodUnderTest, IXunitTest test)
    {
        if (File is null) return;
        System.IO.File.AppendAllText(File, $"{methodUnderTest.ReflectedType!.FullName}.{methodUnderTest.Name}\\t{System.Diagnostics.Stopwatch.GetElapsedTime(_start).TotalSeconds:0.000}\\t{string.Join(',', M.Hits.Keys.Order())}\\n");
        M.Hits.Clear();
    }
}
''')
json.dump(mp,open(D+'/muts.map','w'),indent=0,ensure_ascii=False); print(len(mp),'mutants',bad,'bad')
