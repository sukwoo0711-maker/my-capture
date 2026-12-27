import re,sys,base64,collections,os
d=sys.argv[1]
for n in sys.argv[2:]:
    parts=collections.defaultdict(list); names={}
    for l in open(f'{d}/{n}.log',encoding='utf-8',errors='replace'):
        l=re.sub(r'^\ufeff?[0-9T:.\-]+Z ','',l).rstrip()
        m=re.match(r'\s+shot (\d+) (.*)',l)
        if m: names[m[1]]=m[2]
        m=re.match(r'IMG (\d+) (\S+)',l)
        if m: parts[m[1]].append(m[2])
    os.makedirs(f'{d}/{n}',exist_ok=True)
    for k,v in parts.items(): open(f'{d}/{n}/{int(k):02d}-{re.sub("[^A-Za-z0-9]+","_",names.get(k,""))}.jpg','wb').write(base64.b64decode(''.join(v)))
    print(n,len(parts))
