"""Regression checks for truthful multi-repository verification records."""
import csv,json,pathlib,subprocess,sys,tempfile,unittest
SCRIPT=pathlib.Path(__file__).with_name('update-site-matrix.py')
STAGES=('Home','Category','Search','Detail','Play')
def record(repo,key='shared',status='PASS'):
 return {'RepositoryId':repo,'Repository':repo,'Key':key,'Name':key,'Type':'3','Api':'csp_Fixture','Implementation':'fixture',**{s:{'Status':status,'Summary':status} for s in STAGES}}
class SiteMatrixTests(unittest.TestCase):
 def setUp(self):
  self.temp=tempfile.TemporaryDirectory();self.addCleanup(self.temp.cleanup);self.root=pathlib.Path(self.temp.name);self.matrix=self.root/'matrix.csv';self.probe=self.root/'probe.jsonl'
 def write(self,rows):
  self.probe.write_text('\n'.join(json.dumps(r) for r in rows),encoding='utf-8')
  subprocess.run([sys.executable,str(SCRIPT),str(self.probe),'--matrix',str(self.matrix),'--date','2026-12-04'],check=True,capture_output=True)
  with self.matrix.open(encoding='utf-8-sig',newline='') as f:return list(csv.DictReader(f))
 def test_shared_keys_are_scoped_to_warehouse(self):
  rows=self.write([record('warehouse-a'),record('warehouse-b')]);self.assertEqual(len(rows),2);self.assertEqual({r['repository_id'] for r in rows},{'warehouse-a','warehouse-b'})
 def test_latest_blocked_result_replaces_historical_pass(self):
  self.write([record('warehouse-a')]);rows=self.write([record('warehouse-a',status='BLOCKED')]);self.assertEqual(len(rows),1);self.assertTrue(all(rows[0][s.lower()]=='BLOCKED' for s in STAGES))
 def test_resolved_media_is_not_promoted_to_playback_pass(self):
  row=record('warehouse-a');row['Play']['Status']='RESOLVED';rows=self.write([row]);self.assertEqual(rows[0]['play'],'RESOLVED')
 def test_legacy_rows_do_not_replace_identically_named_new_warehouse(self):
  legacy=record('legacy');del legacy['RepositoryId'];del legacy['Repository'];self.write([legacy]);rows=self.write([record('warehouse-a')]);self.assertEqual(len(rows),2)
if __name__=='__main__':unittest.main()
