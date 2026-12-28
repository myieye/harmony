"""run.py OUT CAP [ids...]: each mutant only with the tests that reach it, rarest first, up to CAP seconds of tests. Slots: env SLOTS"""
import sys,os,subprocess,threading,queue,time,json,re,collections
D=os.path.dirname(os.path.abspath(__file__)); out,cap=sys.argv[1],float(sys.argv[2])
T=os.environ.get('TREE','/home/user/wt-hmut')+'/src/artifacts/bin/SIL.Harmony.Tests/release/SIL.Harmony.Tests'
mp=json.load(open(D+'/muts.map')); cov=collections.defaultdict(lambda: collections.Counter()); time_=collections.Counter()
for l in open(os.environ.get('COV','/tmp/x/hm/cov.txt')):
    m,s,ids=l.rstrip('\n').split('\t'); time_[m]+=float(s)
    for i in filter(None,ids.split(',')): cov[i][m]=1
pop=collections.Counter(m for c in cov.values() for m in c)
res=json.load(open(out)) if os.path.exists(out) else {}
ids=sys.argv[3:] or [i for i in mp if i not in res or res[i]['r'] in('timeout','error')]
q=queue.Queue(); [q.put(i) for i in ids]; lock=threading.Lock()
env0=dict(os.environ,PATH='/root/.dotnet:'+os.environ['PATH'],DOTNET_ROOT='/root/.dotnet',TZ='Europe/Vienna')
HINT={'SnapshotWorker.cs':'SnapshotWorker|SnapshotTests|DataModelReference|DeleteAndCreate|DataModelIntegrity|Unreadable|ModelVersion|Rewound|LateCommit','SnapshotReplay.cs':'Rebuild|Rewound|Unreadable|ModelVersion|Interceptor|Regenerate','CrdtRepository.cs':'UnknownProjected|ProjectionOrder|Rebuild|ModelVersion|Unreadable|Rewound|Interceptor|Regenerate|RepositoryTests','FastProjection.cs':'Projection|Projected|Rewound|Rebuild',
'SnapshotView.cs':'SnapshotView|QueryPlan|SnapshotTests|ModelAtCommit|Rebuild','SnapshotCheckpointPolicy.cs':'Checkpoint|LateCommit|Rebuild','PeekThenConcreteChangeConverter.cs':'Converter|Unreadable|ModelVersion|JsonSync','ModelVersionService.cs':'ModelVersion|Unreadable','DataModel.cs':'Unreadable|ModelAtCommit|SnapshotTests|Sync|DataModelInteg','QueryHelpers.cs':'Sync|QueryHelper|Commit','CommitBase.cs':'Commit|HybridDate|Query|Sync'}
def hint(i,m): return 0 if re.search(HINT.get(mp[i][0],'^$'),m) else 1
def work():
    while True:
        try: i=q.get_nowait()
        except queue.Empty: return
        t0=time.time(); pick=[]; x=0
        for m in sorted(cov[i],key=lambda m:(hint(i,m),time_[m]>4,pop[m],time_[m])):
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
