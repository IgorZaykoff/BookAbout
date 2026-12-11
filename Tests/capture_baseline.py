# Считывает контрольные показатели из имеющихся артефактов без генерации. Следы чтения кэша нельзя
# использовать как число оплаченных запросов.

"""Read-only baseline capture. Does not load credentials or call a model.
Usage: python Tests/capture_baseline.py data output.json
Historical cloud.response records can include cache reuse; they are not billing counters.
"""
import collections, json, pathlib, subprocess, sys
root=pathlib.Path(sys.argv[1]); output=pathlib.Path(sys.argv[2])
counts=collections.Counter(); stage_counts=collections.Counter(); tokens=collections.Counter()
for log in sorted((root/'logs').glob('*.jsonl')):
    for line in log.open(encoding='utf-8-sig'):
        try: row=json.loads(line)
        except ValueError: continue
        event=row.get('Event','');counts[event]+=1;data=row.get('Data') or {}
        if event in ('retelling.request','significance.request'):
            stage=str(data.get('stage',''))
            kind=next((x for x in ('material-review','volume','repair','revision','prepare','rate','write','edit') if x in stage),'other')
            stage_counts[event+'/'+kind]+=1
        if event=='cloud.response':
            for field in ('InputTokens','OutputTokens','ReasoningTokens'):tokens[field]+=data.get(field,0)
books=[]
for file in (root/'books').glob('*/book.json'):
    book=json.loads(file.read_text(encoding='utf-8-sig'));books.append({'BookId':file.parent.name,'Characters':len(book['Text'])})
selected=min(books,key=lambda b:b['Characters']) if books else None
report={'SourceCommit':subprocess.check_output(['git','rev-parse','HEAD'],text=True).strip(),
    'HistoricalEventCounts':dict(counts),'HistoricalStageCounts':dict(stage_counts),
    'LoggedResponseTokensNotBilling':dict(tokens),'ControlBook':selected,
    'QualityFixtures':['PlanVolumeChecks','SignificanceChecks','StorySpeedChecks','LiteraryChecks'],
    'MissingHistoricalMetrics':['actual HTTP entity bytes','cached input tokens','request-correlated elapsed time'],
    'Scope':'Saved logs only. No live generation, quality evaluation or end-to-end timing performed.'}
output.parent.mkdir(parents=True,exist_ok=True);output.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
print('Baseline captured; no model calls.')
