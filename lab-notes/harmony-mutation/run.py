"""run.py OUT CAP [ids...]: each mutant only with the tests that reach it, rarest first, up to CAP seconds of tests. Slots: env SLOTS"""
import sys,os,subprocess,threading,queue,time,json,re,collections
D=os.path.dirname(os.path.abspath(__file__)); out,cap=sys.argv[1],float(sys.argv[2])
T='/home/user/wt-hmut/src/artifacts/bin/SIL.Harmony.Tests/release/SIL.Harmony.Tests'
mp=json.load(open(D+'/muts.map')); cov=collections.defaultdict(lambda: collections.Counter()); time_=collections.Counter()
for l in open(os.environ.get('COV','/tmp/x/hm/cov.txt')):
    m,s,ids=l.rstrip('\n').split('\t'); time_[m]+=float(s)
    for i in filter(None,ids.split(',')): cov[i][m]=1
pop=collections.Counter(m for c in cov.values() for m in c)
res=json.load(open(out)) if os.path.exists(out) else {}
ids=sys.argv[3:] or [i for i in mp if i not in res or res[i]['r'] in('timeout','error')]
q=queue.Queue(); [q.put(i) for i in ids]; lock=threading.Lock()
env0=dict(os.environ,PATH='/root/.dotnet:'+os.environ['PATH'],DOTNET_ROOT='/root/.dotnet',TZ='Europe/Vienna')
def work():
    while True:
        try: i=q.get_nowait()
        except queue.Empty: return
        t0=time.time(); pick=[]; x=0
        for m in sorted(cov[i],key=lambda m:(time_[m]>3,pop[m],time_[m])):
            if x+time_[m]>cap and pick: continue
            pick.append(m); x+=time_[m]
        if not pick: r,f='uncovered',[]
        else:
            p=subprocess.Popen([T,'--stop-on-fail','on','--no-progress','--no-ansi','--parallel','none','--filter-not-trait','Category=Performance','--filter-method']+pick,env=dict(env0,MUT=i),stdout=subprocess.PIPE,stderr=subprocess.STDOUT,text=True,start_new_session=True,cwd='/tmp/x/hm')
            try: o,_=p.communicate(timeout=400)
            except subprocess.TimeoutExpired: os.killpg(p.pid,9); o=''; r,f='timeout',[]
            else:
                f=[a for a in re.findall(r'^failed (\S.*?) \(',o,re.M)][:2]
                r='survived' if p.returncode==0 and 'Test run summary: Passed!' in o else 'caught' if f else 'error'
                if r=='error': f=[o[-500:]]
        with lock:
            res[i]=dict(r=r,f=f,s=round(time.time()-t0),n=f'{len(pick)}/{len(cov[i])}'); json.dump(res,open(out,'w'),indent=0); print(i,r,round(time.time()-t0),res[i]['n'],[y[-90:] for y in f],flush=True)
ts=[threading.Thread(target=work) for _ in range(int(os.environ.get('SLOTS','3')))]; [t.start() for t in ts]; [t.join() for t in ts]
print(collections.Counter(v['r'] for v in res.values()))
