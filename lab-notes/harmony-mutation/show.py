import json,sys
m=json.load(open('/home/user/wt-h16/lab-notes/harmony-mutation/muts.map')); r=json.load(open(sys.argv[1]))
for i,v in sorted(r.items()):
    if v['r']!='caught' and (len(sys.argv)<3 or i>sys.argv[2]):
        f,o,n,k=m[i]; k=[a for a in m if m[a][1]==o].index(i); print(i,v['r'],v['n'],'#%d'%(k+1),n.strip()[:330].replace('\n',' '))
