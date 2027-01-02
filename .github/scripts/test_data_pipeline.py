import json, pathlib, re, unittest
ROOT=pathlib.Path(__file__).resolve().parents[2]
class CatalogTests(unittest.TestCase):
    def test_key_university_count(self):
        data=json.loads((ROOT/'Data/key-universities.json').read_text(encoding='utf-8'))
        self.assertEqual(112,len(data['universities']))
        self.assertEqual(112,len({x['id'] for x in data['universities']}))
    def test_filter_keywords(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        self.assertIn('二维码',source); self.assertIn('校徽',source); self.assertIn('Public domain',source)
    def test_pipeline_contract(self):
        workflow=(ROOT/'.github/workflows/process-subjects.yml').read_text(encoding='utf-8')
        self.assertIn('workflow_run',workflow); self.assertIn('wallpaper-data-latest',workflow)
if __name__=='__main__': unittest.main()
