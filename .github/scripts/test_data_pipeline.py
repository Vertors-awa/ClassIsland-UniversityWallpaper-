import hashlib, importlib.util, json, pathlib, tempfile, unittest, zipfile, sys, types
ROOT=pathlib.Path(__file__).resolve().parents[2]

class PlainText:
    def __init__(self, value):
        from html.parser import HTMLParser
        class TextExtractor(HTMLParser):
            def __init__(self):
                super().__init__()
                self.parts = []
            def handle_data(self, data):
                self.parts.append(data)
        parser = TextExtractor()
        parser.feed(value or "")
        self.value = " ".join(parser.parts)
    def get_text(self, *args, **kwargs):
        return self.value


def load_collector_module():
    # The tested helpers are pure metadata filters; stub network/image dependencies
    # so the unit tests remain runnable in the lightweight CI validation job.
    fake_requests = types.ModuleType('requests')
    fake_requests.compat = types.SimpleNamespace()
    fake_bs4 = types.ModuleType('bs4')
    fake_bs4.BeautifulSoup = lambda value, *args, **kwargs: PlainText(value)
    fake_pil = types.ModuleType('PIL')
    fake_pil.Image = types.SimpleNamespace()
    modules = {'requests': fake_requests, 'bs4': fake_bs4, 'PIL': fake_pil}
    previous = {key: sys.modules.get(key) for key in modules}
    try:
        sys.modules.update(modules)
        return load_module(ROOT/'.github/scripts/collect_university_data.py', 'collector_behavior_test')
    finally:
        for key, value in previous.items():
            if value is None:
                sys.modules.pop(key, None)
            else:
                sys.modules[key] = value


def load_module(path, name):
    spec=importlib.util.spec_from_file_location(name, path)
    module=importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

class CatalogTests(unittest.TestCase):
    def test_key_university_count(self):
        data=json.loads((ROOT/'Data/key-universities.json').read_text(encoding='utf-8'))
        self.assertEqual(112,len(data['universities']))
        self.assertEqual(112,len({x['id'] for x in data['universities']}))

    def test_filter_and_source_coverage(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        for keyword in ('二维码','校徽','校标','logo','Public domain','CC BY-SA','pytesseract','PROMO =','qualityScore','filterVersion'):
            self.assertIn(keyword,source)
        for source_name in ('openverse_candidates','commons_candidates','monoroll_candidates','official_candidates','internet_archive_candidates','loc_candidates'):
            self.assertIn(source_name,source)
        self.assertIn('"sourceStatuses"',source)
        self.assertIn('"imageSourceStatusCounts"',source)
        self.assertIn('https://archive.org/advancedsearch.php',source)
        self.assertNotIn('FLICKR_API_KEY',source)
        self.assertNotIn('EUROPEANA_API_KEY',source)
        self.assertIn('"personalUseCatalog"',source)
        self.assertIn('validate_existing_image',source)
        self.assertIn('+12',source)
        self.assertIn('validate_public_url',source)
        self.assertIn('address.is_global',source)
        self.assertIn('NETWORK_WORKERS = 16',source)
        self.assertIn('HOST_LOCKS.setdefault(host, threading.Lock())',source)
        self.assertIn('with host_lock:', source)
        self.assertIn('response = session.get(', source)
        self.assertIn('HOST_MIN_INTERVAL = 2.0', source)
        self.assertIn('REQUEST_CONNECT_TIMEOUT = 10', source)
        self.assertIn('REQUEST_READ_TIMEOUT = 25', source)
        self.assertIn('REQUEST_RETRIES = 3', source)
        self.assertIn('except (requests.ConnectionError, requests.Timeout, OSError)', source)
        self.assertIn('timeout=(TEST_CONNECT_TIMEOUT if COLLECTION_TEST_MODE else REQUEST_CONNECT_TIMEOUT, min(TEST_READ_TIMEOUT, timeout) if COLLECTION_TEST_MODE else max(REQUEST_READ_TIMEOUT, min(timeout, 60)))', source)
        self.assertIn('timeout=45', source)
        self.assertIn('timeout=30', source)
        self.assertIn('timeout=3,check=True',source)
        self.assertIn('timeout=8)',source)
        self.assertIn('[source:start]',source)
        self.assertIn('[source:done]',source)
        self.assertIn('CPU_WORKERS = min(2, os.cpu_count() or 2)',source)
        self.assertIn('threading.BoundedSemaphore(NETWORK_WORKERS)',source)
        self.assertIn('with CPU_PROCESSING:',source)
        self.assertIn('NETWORK_REQUEST_SLOTS = threading.BoundedSemaphore(8)',source)
        self.assertIn('MAX_IMAGE_DOWNLOADS_PER_SCHOOL = 30',source)
        self.assertIn('candidate_sources_seconds',source)
        self.assertIn('https://zh.wikipedia.org/w/api.php',source)
        self.assertIn('https://en.wikipedia.org/w/api.php',source)
        self.assertIn('"textSourceErrors"',source)
        self.assertIn('"candidateCountsBySource"',source)
        self.assertIn('"textSourceErrorCount"',source)
        self.assertIn('image_download_and_screen_seconds',source)
        self.assertIn('skippedDownloadCandidates',source)
        self.assertIn('[school:failed]',source)
        self.assertIn('collage',source)
        campus=(ROOT/'Services/CampusContentService.cs').read_text(encoding='utf-8')
        self.assertIn('EnablePersonalUseOfficialImages',campus)
        self.assertIn('? FindMonoRollImagesAsync',campus)

    def test_retry_after_parser_handles_seconds_and_http_dates(self):
        module = load_collector_module()
        self.assertEqual(2.0, module.retry_after_seconds(""))
        self.assertEqual(3.0, module.retry_after_seconds("3"))
        self.assertEqual(300.0, module.retry_after_seconds("300"))
        self.assertEqual(300.0, module.retry_after_seconds("900"))
        self.assertEqual(2.0, module.retry_after_seconds("not-a-date"))
        # A test run must never sleep for a provider's multi-hour Retry-After value.
        self.assertEqual(3.0, module.retry_after_seconds("77267", max_wait=3.0))
        self.assertEqual(3.0, module.retry_after_seconds("900", max_wait=3.0))
        self.assertEqual(3.0, module.retry_after_seconds(
            "Wed, 21 Oct 2037 07:28:00 GMT", max_wait=3.0
        ))

    def test_sample_test_mode_uses_fast_fail_network_policy(self):
        module = load_collector_module()
        self.assertEqual(3.0, module.TEST_RETRY_AFTER_CAP_SECONDS)
        self.assertEqual(5, module.TEST_CONNECT_TIMEOUT)
        self.assertEqual(10, module.TEST_READ_TIMEOUT)
        self.assertEqual(2, module.TEST_REQUEST_RETRIES)
        self.assertEqual(3, module.retry_after_seconds("77267", max_wait=module.TEST_RETRY_AFTER_CAP_SECONDS))

    def test_sample_mode_does_not_retry_http_429(self):
        module = load_collector_module()
        calls = []

        class FakeResponse:
            status_code = 429
            is_redirect = False
            headers = {"Retry-After": "77267", "Content-Type": "text/plain",
                       "Server": "cloudflare", "X-Request-ID": "test-request"}
            text = "rate limited"
            def close(self):
                pass

        class FakeSession:
            def __init__(self):
                self.headers = {}
                self.trust_env = True
            def __enter__(self):
                return self
            def __exit__(self, *args):
                return False
            def get(self, *args, **kwargs):
                calls.append((args, kwargs))
                return FakeResponse()

        module.requests = types.SimpleNamespace(
            Session=FakeSession, HTTPError=RuntimeError,
            ConnectionError=OSError, Timeout=TimeoutError
        )
        module.validate_public_url = lambda url: None
        module.COLLECTION_TEST_MODE = True
        module.HOST_LAST_REQUEST.clear()
        module.HOST_COOLDOWN_UNTIL.clear()
        original_sleep = module.time.sleep
        module.time.sleep = lambda seconds: None
        try:
            with self.assertRaisesRegex(RuntimeError, "HTTP request failed"):
                module.get("https://api.openverse.org/test")
        finally:
            module.time.sleep = original_sleep
        self.assertEqual(1, len(calls))

    def test_rate_limit_cooldown_is_shared_by_all_requests_to_a_host(self):
        module = load_collector_module()
        module.HOST_LAST_REQUEST.clear()
        module.HOST_COOLDOWN_UNTIL.clear()
        module.HOST_MIN_INTERVAL = 2.0
        module.HOST_MIN_INTERVALS = {"commons.wikimedia.org": 5.0}
        module.extend_host_cooldown("commons.wikimedia.org", 15.0, now=100.0)
        self.assertEqual(15.0, module.host_wait_seconds("commons.wikimedia.org", now=100.0))
        self.assertEqual(5.0, module.host_wait_seconds("commons.wikimedia.org", now=110.0))
        self.assertEqual(0.0, module.host_wait_seconds("commons.wikimedia.org", now=115.0))
        self.assertEqual(0.0, module.host_wait_seconds("api.example", now=100.0))

    def test_network_diagnostic_covers_two_runner_platforms_and_sources(self):
        workflow = (ROOT/'.github/workflows/diagnose-image-source-network.yml').read_text(encoding='utf-8')
        diagnostic = (ROOT/'.github/scripts/diagnose_image_sources.py').read_text(encoding='utf-8')
        self.assertIn('ubuntu-latest', workflow)
        self.assertIn('windows-latest', workflow)
        for host in ('api.openverse.org', 'commons.wikimedia.org', 'archive.org',
                     'www.loc.gov', 'www.digitalcommonwealth.org', 'www.zju.edu.cn'):
            self.assertIn(host, diagnostic)
        self.assertIn('dns_ms', diagnostic)
        self.assertIn('tls_ms', diagnostic)
        self.assertIn('http_status', diagnostic)

    def test_wikipedia_match_requires_school_identity(self):
        module=load_collector_module()
        school='清华大学'
        self.assertTrue(module.wiki_hit_is_relevant(school, {'title':'清华大学'}))
        self.assertTrue(module.wiki_hit_is_relevant(school, {
            'title':'清华大学（中国高等学校）','snippet':'清华大学是一所综合性大学。'
        }))
        self.assertFalse(module.wiki_hit_is_relevant(school, {
            'title':'清华大学历史','snippet':'相关历史沿革资料。'
        }))
        self.assertTrue(module.wiki_hit_is_relevant(school, {
            'title':'清华大学','snippet':'清华大学是中国的一所高等学校。'
        }))
        self.assertFalse(module.wiki_hit_is_relevant(school, {
            'title':'清华大学校友会','snippet':'清华大学校友组织与活动。'
        }))
        self.assertFalse(module.wiki_hit_is_relevant(school, {
            'title':'清华大学出版社','snippet':'出版图书与学术刊物。'
        }))
        self.assertFalse(module.wiki_hit_is_relevant(school, {
            'title':'北京大学','snippet':'中国的一所大学。'
        }))

    def test_shared_image_metadata_filter(self):
        module=load_collector_module()
        self.assertTrue(module.image_metadata_allowed('清华大学校园风景与校园图书馆'))
        self.assertTrue(module.image_metadata_allowed('University campus landscape'))
        self.assertFalse(module.image_metadata_allowed('Library interior'))
        self.assertFalse(module.image_metadata_allowed('Modern building facade'))
        self.assertFalse(module.image_metadata_allowed('Landscape beside a library'))
        self.assertFalse(module.image_metadata_allowed('清华大学毕业合影 校园'))
        self.assertFalse(module.image_metadata_allowed('Campus crowd event'))
        self.assertFalse(module.image_metadata_allowed('清华大学校徽'))
        self.assertFalse(module.image_metadata_allowed('random landscape'))

    def test_all_image_sources_use_shared_metadata_filter(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        functions={
            'official-site':('def official_candidates(', 'def commons_candidates('),
            'wikimedia-commons':('def commons_candidates(', 'def openverse_candidates('),
            'openverse':('def openverse_candidates(', '_MONOROLL_CACHE = None'),
            'monoroll':('def monoroll_candidates(', 'def quality_score('),
            'loc':('def loc_candidates(', 'def openverse_candidates('),
            'cleveland-museum':('def cleveland_museum_candidates(', 'def art_institute_candidates('),
            'art-institute':('def art_institute_candidates(', 'def monoroll_candidates('),
        }
        for name,(start,end) in functions.items():
            with self.subTest(source=name):
                body=source[source.index(start):source.index(end)]
                self.assertIn('image_metadata_allowed(', body)



    def test_openverse_anonymous_page_size_respects_limit_and_maps_licenses(self):
        module = load_collector_module()
        captured = {}
        class Response:
            def json(self):
                return {"results": [
                    {"title": "武汉大学校园全景", "description": "校园风景", "license": "cc0",
                     "url": "https://images.example/wuhan.jpg", "foreign_landing_url": "https://openverse.org/image/1"},
                    {"title": "毕业合影", "description": "武汉大学校园", "license": "cc0",
                     "url": "https://images.example/group.jpg"}
                ]}
        original_get = module.get
        original_compat = module.requests.compat
        try:
            module.get = lambda url, **kwargs: (captured.setdefault("url", url) and Response())
            module.requests.compat = types.SimpleNamespace(
                urlencode=lambda params: (captured.setdefault("params", dict(params)) and "encoded")
            )
            result = module.openverse_candidates({"name": "武汉大学"})
        finally:
            module.get = original_get
            module.requests.compat = original_compat
        self.assertEqual(20, captured["params"]["page_size"])
        self.assertEqual("cc0,by,by-sa,pdm", captured["params"]["license"])
        self.assertEqual(1, len(result))
        self.assertEqual("CC0", result[0]["license"])
        self.assertTrue(result[0]["redistributable"])


    def test_wallpaper_filter_requires_hd_resolution_and_visual_deduplication(self):
        source = (ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        self.assertIn('if w<1280 or h<720: return None', source)
        self.assertIn('def perceptual_image_hash(', source)
        self.assertIn('def remove_visual_duplicates(', source)
        self.assertIn('unique_images = remove_visual_duplicates(', source)
        self.assertIn('campus-filter-v5', source)

    def test_openverse_anonymous_page_size_never_exceeds_twenty(self):
        source = (ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        body = source[source.index('def openverse_candidates('):source.index('_MONOROLL_CACHE = None')]
        self.assertIn('"page_size": 20', body)
        self.assertNotIn('"page_size": 30', body)

    def test_monoroll_requires_explicit_target_school(self):
        module=load_collector_module()
        self.assertTrue(module.monoroll_matches_school('清华大学校园全景', '清华大学'))
        self.assertTrue(module.monoroll_matches_school('Tsinghua University campus', 'Tsinghua University'))
        self.assertFalse(module.monoroll_matches_school('北京大学校园风景', '清华大学'))
        self.assertFalse(module.monoroll_matches_school('University campus library', '清华大学'))

    def test_existing_image_filter_version_and_metadata_gate(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        self.assertIn('campus-filter-v5', source)
        self.assertNotIn('campus-filter-v3" and expected_sha: return True', source)
        module=load_collector_module()
        self.assertFalse(module.image_metadata_allowed('Library interior'))
        self.assertFalse(module.image_metadata_allowed('清华大学毕业合影 校园'))

    def test_monoroll_rejects_related_organizations(self):
        module = load_collector_module()
        self.assertTrue(module.monoroll_matches_school("清华大学校园全景", "清华大学"))
        self.assertTrue(module.monoroll_matches_school("Tsinghua University campus", "Tsinghua University"))
        self.assertFalse(module.monoroll_matches_school("清华大学出版社校园照片", "清华大学"))
        self.assertFalse(module.monoroll_matches_school("清华大学校友会活动", "清华大学"))
        self.assertFalse(module.monoroll_matches_school("清华大学附属医院建筑", "清华大学"))
        self.assertFalse(module.monoroll_matches_school("北京大学校园风景", "清华大学"))
        self.assertFalse(module.monoroll_matches_school("University campus library", "清华大学"))

    def test_retained_images_receive_current_filter_version(self):
        source = (ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        self.assertIn('retained["filterVersion"]="campus-filter-v5"', source)
        self.assertNotIn('retained["filterVersion"]="campus-filter-v3"', source)

    def test_v4_fast_path_requires_matching_sha256(self):
        module = load_collector_module()

        class ValidImage:
            size = (1920, 1080)
            mode = "RGB"
            def verify(self):
                pass
            def convert(self, mode):
                return self

        with tempfile.TemporaryDirectory() as tmp:
            path = pathlib.Path(tmp) / "campus.jpg"
            payload = b"test-image-payload"
            path.write_bytes(payload)
            digest = hashlib.sha256(payload).hexdigest()
            original_image = module.Image
            try:
                calls = []
                module.Image = types.SimpleNamespace(
                    open=lambda stream: (calls.append(True) or ValidImage())
                )
                base = {"title": "清华大学校园风景", "license": "CC BY 4.0",
                        "filterVersion": "campus-filter-v5"}

                # A valid v4 digest may use the fast path without decoding the image.
                self.assertTrue(module.validate_existing_image(
                    path, {**base, "sha256": digest}
                ))
                self.assertEqual([], calls)

                # Missing digest must trigger full image inspection, not fast-path acceptance.
                self.assertTrue(module.validate_existing_image(path, base))
                self.assertEqual(2, len(calls))

                # Malformed or mismatched supplied digests fail closed.
                self.assertFalse(module.validate_existing_image(
                    path, {**base, "sha256": "not-a-sha256"}
                ))
                self.assertFalse(module.validate_existing_image(
                    path, {**base, "sha256": "0" * 64}
                ))
            finally:
                module.Image = original_image

    def test_mobileclip2_visual_audit_validates_probabilities_and_profiles(self):
        module = load_collector_module()
        count = len(module.VISION_LABELS)
        self.assertEqual(8, count)
        campus = [0.02] * count
        campus[0] = 0.68
        campus[5] = 0.20
        module.VISION_AUDIT_PROFILE = 'strict'
        self.assertEqual(('pass', 'campus-scene-mobileclip2'), module.classify_vision_scores(campus))
        signage = [0.02] * count
        signage[0] = 0.10
        signage[1] = 0.78
        self.assertEqual(('reject', 'signage'), module.classify_vision_scores(signage))
        graphic = [0.02] * count
        graphic[0] = 0.20
        graphic[7] = 0.68
        self.assertEqual(('reject', 'graphic_or_collage'), module.classify_vision_scores(graphic))
        relaxed = [0.09] * count
        relaxed[0] = 0.24
        relaxed[5] = 0.22
        module.VISION_AUDIT_PROFILE = 'relaxed'
        self.assertEqual(('pass', 'campus-scene-mobileclip2'), module.classify_vision_scores(relaxed))
        unrelated = [0.02] * count
        unrelated[0] = 0.20
        unrelated[6] = 0.68
        self.assertEqual(('reject', 'unrelated_scene'), module.classify_vision_scores(unrelated))
        self.assertEqual(('review', 'invalid-model-output'), module.classify_vision_scores([0.1]))
        self.assertEqual(('review', 'invalid-model-output'), module.classify_vision_scores([0.1] * 7 + [float('nan')]))
        self.assertEqual(('review', 'invalid-model-output'), module.classify_vision_scores([0.1] * 7 + [1.1]))
        self.assertEqual(('review', 'invalid-model-output'), module.classify_vision_scores([0.1] * 7 + [-0.1]))

    def test_school_search_aliases_cover_all_isolated_sample_schools(self):
        module = load_collector_module()
        expected = {
            "清华大学": "Tsinghua University",
            "北京理工大学": "Beijing Institute of Technology",
            "浙江大学": "Zhejiang University",
            "武汉大学": "Wuhan University",
            "四川大学": "Sichuan University",
        }
        for school_name, english_name in expected.items():
            with self.subTest(school=school_name):
                self.assertIn(english_name, module.school_search_names({"name": school_name}))
        self.assertNotIn("National Tsing Hua University", module.school_search_names({"name": "清华大学"}))

    def test_optional_image_sources_are_registered_and_license_gated(self):
        source = (ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        workflow = (ROOT/'.github/workflows/collect-university-data.yml').read_text(encoding='utf-8')
        for name in ('flickr_candidates', 'europeana_candidates', 'smithsonian_candidates'):
            self.assertIn(name, source)
            self.assertIn(name, source[source.index('source_functions='):])
        self.assertIn('FLICKR_API_KEY', workflow)
        self.assertIn('EUROPEANA_API_KEY', workflow)
        self.assertIn('SMITHSONIAN_API_KEY', workflow)
        self.assertIn('"redistributable": True', source)
        self.assertIn('license_name not in LICENSES', source)

    def test_keyless_museum_sources_are_registered_and_fail_closed_on_rights(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        for name in ('cleveland_museum_candidates', 'art_institute_candidates'):
            self.assertIn(name, source)
            self.assertIn(name, source[source.index('source_functions='):])
        cma=source[source.index('def cleveland_museum_candidates('):source.index('def art_institute_candidates(')]
        aic=source[source.index('def art_institute_candidates('):source.index('def monoroll_candidates(')]
        self.assertIn('"cc0": 1', cma)
        self.assertIn('share_license_status', cma)
        self.assertIn('is_public_domain', aic)
        self.assertIn('"redistributable": True', cma)
        self.assertIn('"redistributable": True', aic)

    def test_visual_model_is_collection_only_and_never_changes_license_gate(self):
        source = (ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        workflow = (ROOT/'.github/workflows/collect-university-data.yml').read_text(encoding='utf-8')
        project = (ROOT/'ClassIsland.UniversityWallpaper.csproj').read_text(encoding='utf-8')
        self.assertIn('MobileCLIP2-S0 (OpenCLIP; dfndr2b)', source)
        self.assertIn('VISION_PROMPT_VERSION = "campus-v4-mobileclip2"', source)
        self.assertIn('VISION_AUDIT_PROFILE = os.environ.get("CAMPUS_VISION_PROFILE", "strict")', source)
        self.assertIn('assert vision.get(\'profile\') == \'relaxed\'', workflow)
        self.assertIn('campus-v4-mobileclip2-softmax', source)
        self.assertIn('"sweepEnabled": bool(COLLECTION_TEST_MODE and VISION_SWEEP_ENABLED', source)
        self.assertIn('"thresholdSweepFloors": list(VISION_SWEEP_FLOORS)', source)
        self.assertIn('CAMPUS_VISION_SWEEP: "1"', workflow)
        self.assertIn("lecture halls, teaching buildings, libraries", source)
        self.assertIn("lakes, ponds, courtyards, walkways", source)
        self.assertIn("documentary photo", source)
        self.assertIn('CAMPUS_VISION_MODEL', workflow)
        self.assertIn('verdict != "pass"', source)
        self.assertIn('if not candidate.get("redistributable"): return None', source)
        self.assertNotIn('transformers', project.lower())
        self.assertNotIn('torch', project.lower())

    def test_plugin_has_no_bundled_model_runtime(self):
        project=(ROOT/'ClassIsland.UniversityWallpaper.csproj').read_text(encoding='utf-8')
        transition=(ROOT/'Services/WallpaperTransitionService.cs').read_text(encoding='utf-8')
        self.assertNotIn('Microsoft.ML.OnnxRuntime',project)
        self.assertNotIn('u2netp.onnx',project)
        self.assertNotIn('InferenceSession',transition)
        self.assertIn('.subject.png',transition)
        self.assertIn('CreateFinalWallpaperPath',transition)
        self.assertIn('previousTextLayers',transition)
        self.assertIn('14 * (1 - titleOpacity)',transition)
        self.assertIn('16 * (1 - descriptionOpacity)',transition)
        self.assertIn('glassBackground = CreateBlurred',transition)
        self.assertIn('CopyImageForWallpaper', (ROOT/'Services/CampusContentService.cs').read_text(encoding='utf-8'))
        self.assertIn('GetActiveFullDescription', (ROOT/'Services/CampusContentService.cs').read_text(encoding='utf-8'))
        self.assertIn('查看当前高校完整介绍', (ROOT/'Views/SettingsPage.cs').read_text(encoding='utf-8'))
        settings=(ROOT/'Views/SettingsPage.cs').read_text(encoding='utf-8')
        self.assertIn('layoutCombo.SelectedIndex = 3',settings)
        self.assertIn('Canvas.SetLeft(previewPanel',settings)

    def test_incremental_client_contract(self):
        service=(ROOT/'Services/PublishedResourceService.cs').read_text(encoding='utf-8')
        self.assertIn('packageSha256',service)
        self.assertIn('SHA256.HashData',service)
        self.assertIn('packageAsset',service)
        self.assertIn('EnsureSchoolPackageAsync',service)

    def test_release_packaging_hashes_each_school(self):
        module=load_module(ROOT/'.github/scripts/package_release.py','package_release_test')
        with tempfile.TemporaryDirectory() as tmp:
            root=pathlib.Path(tmp)
            stage=root/'wallpaper-data/staging'
            school_dir=root/'wallpaper-data/universities/u1'
            images=school_dir/'images'
            images.mkdir(parents=True)
            stage.mkdir(parents=True)
            image=images/'image-a.jpg'; image.write_bytes(b'fake-jpeg-data')
            description=school_dir/'description.json'; description.write_text('{"concise":"简介","full":"完整介绍"}',encoding='utf-8')
            metadata=school_dir/'metadata.json'; metadata.write_text('{}',encoding='utf-8')
            index={"schemaVersion":1,"generatedAt":1,"universityCount":1,"universities":[{
                "id":"u1","name":"测试大学","description":"wallpaper-data/universities/u1/description.json",
                "images":[{"id":"image-a","file":"wallpaper-data/universities/u1/images/image-a.jpg","sha256":"a"*64}]
            }],"personalUseCatalog":[{"id":"u1","name":"测试大学","candidates":[
                {"title":"来源图片","url":"https://origin.example/image.jpg","page":"https://origin.example/campus","license":"undocumented","redistributable":False}
            ]}]}
            (stage/'index.json').write_text(json.dumps(index),encoding='utf-8')
            module.ROOT=root; module.STAGE=stage; module.RELEASE=root/'release'; module.SCHOOLS=module.RELEASE/'schools'
            module.main()
            result=json.loads((module.RELEASE/'index.json').read_text(encoding='utf-8'))
            school=result['universities'][0]
            archive=module.SCHOOLS/school['packageAsset']
            self.assertTrue((module.RELEASE/'special-index.json').is_file())
            public_index=json.loads((module.RELEASE/'index.json').read_text(encoding='utf-8'))
            self.assertNotIn('personalUseCatalog',public_index)
            special_index=json.loads((module.RELEASE/'special-index.json').read_text(encoding='utf-8'))
            self.assertEqual(1,special_index['schemaVersion'])
            self.assertEqual('https://origin.example/image.jpg',special_index['universities'][0]['candidates'][0]['url'])
            self.assertEqual(hashlib.sha256(archive.read_bytes()).hexdigest(),school['packageSha256'])
            self.assertEqual(archive.stat().st_size,school['packageSizeBytes'])
            with zipfile.ZipFile(archive) as zf:
                self.assertIn('images/image-a.jpg',zf.namelist())
                self.assertIn('description.json',zf.namelist())
                self.assertNotIn('metadata.json',zf.namelist())
            (stage/'previous-index.json').write_text(json.dumps(result),encoding='utf-8')
            module.main()
            self.assertEqual('',(module.RELEASE/'changed-assets.txt').read_text(encoding='utf-8'))
            self.assertFalse(archive.exists())

    def test_pipeline_contract(self):
        collect=(ROOT/'.github/workflows/collect-university-data.yml').read_text(encoding='utf-8')
        process=(ROOT/'.github/workflows/process-subjects.yml').read_text(encoding='utf-8')
        self.assertIn('workflow_dispatch',collect)
        self.assertIn('restore_previous_release.py',collect)
        self.assertIn('workflow_run',process)
        self.assertIn('package_release.py',process)
        self.assertIn('wallpaper-data-latest',process)
        self.assertIn('wallpaper-data-special-latest',process)
        service=(ROOT/'Services/PublishedResourceService.cs').read_text(encoding='utf-8')
        self.assertIn('RefreshSpecialIndexNowAsync',service)
        self.assertIn('SpecialResourceDisclaimerAccepted', (ROOT/'Services/PluginSettings.cs').read_text(encoding='utf-8'))
        page=(ROOT/'Views/SettingsPage.cs').read_text(encoding='utf-8')
        self.assertIn('ShowSpecialResourceDisclaimerAsync',page)
        self.assertIn('同意并继续',page)

    def test_sample_collection_is_parallel_bounded_and_checkpointed(self):
        source=(ROOT/'.github/scripts/collect_university_data.py').read_text(encoding='utf-8')
        workflow=(ROOT/'.github/workflows/collect-university-data.yml').read_text(encoding='utf-8')
        self.assertIn('TEST_MAX_IMAGE_DOWNLOADS_PER_SCHOOL = 12', source)
        self.assertIn('5 if COLLECTION_TEST_MODE else 2', source)
        self.assertIn('def write_checkpoint():', source)
        self.assertIn('temporary.replace(path)', source)
        self.assertIn('write_checkpoint()', source)
        self.assertIn('"partial": len(diagnostics_snapshot) < len(schools)', source)
        self.assertIn('timeout-minutes: 5', workflow)
        self.assertIn('if: always()', workflow)
        self.assertIn('if-no-files-found: warn', workflow)

    def test_sample_vision_threshold_sweep_is_monotonic_and_separate(self):
        module = load_collector_module()
        module.VISION_AUDIT_PROFILE = "relaxed"
        scores = [0.24, 0.12, 0.08, 0.08, 0.08, 0.22, 0.10, 0.08]
        results = module.evaluate_vision_thresholds(scores)
        self.assertEqual(
            [0.18, 0.22, 0.26, 0.30],
            [item["campusFloor"] for item in results],
        )
        self.assertEqual(
            ["pass", "pass", "review", "review"],
            [item["verdict"] for item in results],
        )
        # Strong map/diagram evidence must reject at every relaxed floor.
        graphic_scores = [0.24, 0.05, 0.04, 0.04, 0.04, 0.22, 0.07, 0.30]
        self.assertEqual(
            ["reject"] * 4,
            [item["verdict"] for item in module.evaluate_vision_thresholds(graphic_scores)],
        )
        self.assertFalse(module.image_metadata_allowed("清华大学校园地图与校区平面图"))
        self.assertFalse(module.image_metadata_allowed("University campus diagram"))
        self.assertTrue(module.image_metadata_allowed("清华大学校园实景风光"))

if __name__=='__main__': unittest.main()
