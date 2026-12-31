# Changelog

## v7.1.0-1 (2026-12-14)

### Bug Fixes
- Fix stalled queue association and WebUI session handling ([7e67d64](https://github.com/Feramance/Torrentarr/commit/7e67d649b309ce9437063ed703e6129293a5ac0d))
- Fix remaining WebUI spacing and interaction inconsistencies ([f03dd04](https://github.com/Feramance/Torrentarr/commit/f03dd04b67c8c556851cf74a373ebc1a6d849629))

### Maintenance
- Require the full stall delay after a free-space resume ([b1d8c7d](https://github.com/Feramance/Torrentarr/commit/b1d8c7d81fdb6ca9e28c69fb2e75a704056e1483))
- Protect free-space pauses from stalled torrent replacement ([8204e30](https://github.com/Feramance/Torrentarr/commit/8204e30e3b641a5de7f50f60b0d8e77842c7ca3d))
- Migrate command receipts on rename and forward global share limits ([bd2e4a9](https://github.com/Feramance/Torrentarr/commit/bd2e4a94a5bbf4ed8e0493c67b855d10b3688b88))
- Keep config schema version controlled by the release workflow ([f2fa508](https://github.com/Feramance/Torrentarr/commit/f2fa5088f0ecf50baebdadae86d3b1949bac9a9d))
- Address PR 595 review findings and stabilize SQLite writes ([bca8f06](https://github.com/Feramance/Torrentarr/commit/bca8f06a8120dbf2d42f5f910c783d3326a31d60))
- Preserve inspected torrent and verified replacement identity ([52ac333](https://github.com/Feramance/Torrentarr/commit/52ac333aa71f87c24227ee8861d5edca5ac00e98))
- Verify Arr queue association from observed torrents ([416e38c](https://github.com/Feramance/Torrentarr/commit/416e38cd94d4ac535f06bc8d233696d028cc8b30))
- Bump postcss from 8.5.33 to 8.5.34 in /webui ([ed64c79](https://github.com/Feramance/Torrentarr/commit/ed64c79db4f8edc6e57ef652df40de2f2bb9b61f))
- Align WebUI stream and cookie expiration ([d53a1d0](https://github.com/Feramance/Torrentarr/commit/d53a1d0db28ab8ef69137a116964fa77b271d00f))
- Match qBitrr stalled and finished torrent handling ([972832d](https://github.com/Feramance/Torrentarr/commit/972832d8fca6613484b064b444708721c841c17e))
- Bump Microsoft.EntityFrameworkCore from 10.0.15 to 10.0.16 ([4408e79](https://github.com/Feramance/Torrentarr/commit/4408e79f840a83b092d1a9d6af1e3ac11a371e9f))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.15 to 10.0.16 ([ed01e14](https://github.com/Feramance/Torrentarr/commit/ed01e14360b8e8a4e1338107b68080b30305d8ac))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.15 to 10.0.16 ([45bb20d](https://github.com/Feramance/Torrentarr/commit/45bb20d5948009364b78f5ba000aa717dbb1fdf6))
- Bump @mantine/core from 9.8.1 to 9.9.0 in /webui ([8e7d324](https://github.com/Feramance/Torrentarr/commit/8e7d324ff3827fce7e6a8ce61f46f16b75748cad))
- Bump eslint-plugin-react-refresh from 0.5.7 to 0.5.8 in /webui ([067c54b](https://github.com/Feramance/Torrentarr/commit/067c54bc7fdd1a9e3f72535ed1e0dc51282b1d0d))
- Bump @testing-library/jest-dom from 7.0.1 to 8.0.0 in /webui ([5622d76](https://github.com/Feramance/Torrentarr/commit/5622d7692adb04f5bf484db288d2757672138702))
- Bump msw from 3.0.5 to 3.0.10 in /webui ([d3ac686](https://github.com/Feramance/Torrentarr/commit/d3ac686a62aaf978d2d9896fd5c977665d9e4c79))
- Revoke anonymous streams when WebUI authentication is enabled ([e59849d](https://github.com/Feramance/Torrentarr/commit/e59849df5a46db70ec6f1ddbd747144fbf1b57a6))
- Finish OIDC stream revocation before policy broadcasts ([3f5e51a](https://github.com/Feramance/Torrentarr/commit/3f5e51a3b21a8840695dc901530dc1b0a71f4d6d))
- Revoke OIDC sessions and streams when authorization ends ([d489b06](https://github.com/Feramance/Torrentarr/commit/d489b0612b8cbcb4e3ae740754bc9ab8abace811))
- Harden OIDC sessions and torrent maintenance safeguards ([daae426](https://github.com/Feramance/Torrentarr/commit/daae426d1a8279d7b5f3589a13b7a3788249a5dc))
- Default to optional import confirmation for torrent removal ([c67e8ea](https://github.com/Feramance/Torrentarr/commit/c67e8ea72d58c2b949884177efdc02ef7d63be14))
- Make import confirmation configurable for torrent removal ([927cdf9](https://github.com/Feramance/Torrentarr/commit/927cdf9849a4b793960fe9008123def5ddefc863))
- Bump Microsoft.Extensions.Logging.Abstractions and Serilog.Extensions.Hosting ([76ae6ed](https://github.com/Feramance/Torrentarr/commit/76ae6ed5360702085fe76408b68acda65677ef8b))
- Bump the nuget group with 2 updates ([e47e1c2](https://github.com/Feramance/Torrentarr/commit/e47e1c2f12dfe0f2c7cccf645cbd405aef14b448))
- Keep Mantine core and hooks on the same version ([6129df7](https://github.com/Feramance/Torrentarr/commit/6129df7f8292010b2571d8ebc89bb262910ec72b))
- Honor tracker announce cooldowns in storage resumes ([6f6dc50](https://github.com/Feramance/Torrentarr/commit/6f6dc509c3fcbb3ff38f4e71c364abf8fc0f2d5e))
- Address PR review findings and repair CI validation ([8c4317a](https://github.com/Feramance/Torrentarr/commit/8c4317a3e131b28de2a46726bfa5ca8e423b4157))
- Bump cross-spawn in /webui in the npm_and_yarn group across 1 directory ([c31ceed](https://github.com/Feramance/Torrentarr/commit/c31ceed541f63378c4bfd646bd52eeced8e24967))
- Use installed-file custom format scores for Arr decisions ([2e05dcf](https://github.com/Feramance/Torrentarr/commit/2e05dcf4ad0c74e7916a4f5d3f2e8899adf1c54c))
- Show custom formats in wider media dialogs ([38f572b](https://github.com/Feramance/Torrentarr/commit/38f572b900050392adb19cf2b8221f8e58437f29))
- Refine media detail dialogs across Arr catalogs ([5277a4f](https://github.com/Feramance/Torrentarr/commit/5277a4fca7fbabc9437e8115278033ddd04ac1c9))
- Keep routine tracker and storage waits out of active issues ([d0eea3a](https://github.com/Feramance/Torrentarr/commit/d0eea3adea506ec7d0b5dd91348af76e1fcdeaa4))
- Automate tracker and maintenance issue recovery ([c6f7adf](https://github.com/Feramance/Torrentarr/commit/c6f7adf1af22150aa46660b4162f1b787b35d141))
- Restore spacing within Settings and torrent categories ([be1f6b9](https://github.com/Feramance/Torrentarr/commit/be1f6b933b03b489a0580b85c676049534646215))
- Standardize WebUI navigation, controls, and editors ([a66e5a5](https://github.com/Feramance/Torrentarr/commit/a66e5a5b177633fc4c4e4d6fba7f797726b38268))
- Move instance settings into dialogs and expose connection tests ([fdc77ae](https://github.com/Feramance/Torrentarr/commit/fdc77ae34c9cfb9c1a14f989d3661b996a5e8f14))
- Reoffer legacy tag migration and improve issue guidance ([f542df6](https://github.com/Feramance/Torrentarr/commit/f542df6e43ccab020de366890e3f582e375636c7))
- Queue tag migrations and instance renames without blocking settings saves ([1ac0c54](https://github.com/Feramance/Torrentarr/commit/1ac0c543e92dd78721101dc55452ac287b4a76df))
- Offer verified qBitrr tag migration in the WebUI ([76fe206](https://github.com/Feramance/Torrentarr/commit/76fe2069ca230cc390d9c3f30c51a5eb818585c3))
- Recover torrent pauses and acknowledge tracker warnings ([fae9315](https://github.com/Feramance/Torrentarr/commit/fae9315b77c9ed92924798420ea9b6081caca2c0))
- Recover tracker seeding and guard registration cleanup ([81983e1](https://github.com/Feramance/Torrentarr/commit/81983e1e0e67e5d3475095781772e78b6fe61c20))
- Diagnose dependency failures without blaming torrents ([e8d4b75](https://github.com/Feramance/Torrentarr/commit/e8d4b7527bcbd7dd053c8074ad5233737fffb75f))
- Respect tracker backoff and credit budgeted protection observations ([9273559](https://github.com/Feramance/Torrentarr/commit/927355962741e9540761cc5975b95cce92172188))
- Recover tracker failures and automate guarded unregistered cleanup ([05f40c2](https://github.com/Feramance/Torrentarr/commit/05f40c2d78be9944276bbb47f571aea52283a60f))
- Group tracker and HnR alerts by shared cause ([c778395](https://github.com/Feramance/Torrentarr/commit/c778395651dadde821897572cfa0fd0f74097bd0))
- Reconcile persisted HnR deferrals after fresh protection checks ([7b038d4](https://github.com/Feramance/Torrentarr/commit/7b038d4838c8f958fa344771dc358fc91b472616))
- Avoid duplicate removal incidents for HnR deadline deferrals ([fe2553a](https://github.com/Feramance/Torrentarr/commit/fe2553a4f30139ac5be45e90faf4f976296ffeb6))

---

## v7.0.0-1 (2026-11-17)

### Features
- Add scoped tracker settings and migrate existing rules ([9d1022b](https://github.com/Feramance/Torrentarr/commit/9d1022b1e1e7f5f7b7da971e733471b78d60834b))

### Bug Fixes
- Fix config migration, tracker inspection, and import state ([3380a5c](https://github.com/Feramance/Torrentarr/commit/3380a5c25926c07d4cc43676e5e2e59254296885))
- Fix torrent cleanup retries and console reporting ([f333b7c](https://github.com/Feramance/Torrentarr/commit/f333b7caa3f9c35fd490f906311fe3dfbf51e049))
- Fix Arr activity gaps and harden Torrentarr maintenance ([039f203](https://github.com/Feramance/Torrentarr/commit/039f203563adf6284207fe89ad4f18056fded5b1))
- Fix transfer chart axis labels and hover flicker ([bcfc54f](https://github.com/Feramance/Torrentarr/commit/bcfc54f3e129526d10b9f984a48b6b07b1dcad69))

### Maintenance
- Wait for navigation drawer focus in WebUI test ([12c647d](https://github.com/Feramance/Torrentarr/commit/12c647d5298e624deb693802bef91fda3c1f4c75))
- Preserve tracker assignments and inspect deferred torrents ([1c7fa59](https://github.com/Feramance/Torrentarr/commit/1c7fa5925fb43d9cdce0f9cbe81930fd0a314ab8))
- Bound protection inspection requests per client ([e0c617c](https://github.com/Feramance/Torrentarr/commit/e0c617c5c6b6b902462b6dc41a675db2b2085bad))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.14 to 10.0.15 (#583) ([8717c62](https://github.com/Feramance/Torrentarr/commit/8717c627d2facdbaf3dca46022db420bb020b704))
- Address import pause recovery and repair PR checks ([7511ed2](https://github.com/Feramance/Torrentarr/commit/7511ed2d682d7e6776c6f181866ebcbce6c80373))
- Refine configuration views and torrent automation ([8c70f57](https://github.com/Feramance/Torrentarr/commit/8c70f575d4e581d9c6f25d9ea0ecdc19dfa0cd08))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.14 to 10.0.15 ([ee71262](https://github.com/Feramance/Torrentarr/commit/ee71262450bed03d0a1fa220161ffb0be08ccd0f))
- Bump Microsoft.EntityFrameworkCore from 10.0.14 to 10.0.15 ([4809de9](https://github.com/Feramance/Torrentarr/commit/4809de98cfb0d92370c6c2d4a06d7396526e3b2c))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.14 to 10.0.15 ([ca8a909](https://github.com/Feramance/Torrentarr/commit/ca8a909b87b85cde2dfc37e998bf204e2f6fb044))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.14 to 10.0.15 ([fa79d6d](https://github.com/Feramance/Torrentarr/commit/fa79d6d6c50754bfef52e41736cbf4f84331ec0e))
- build(deps): bump @mantine/hooks from 9.7.4 to 9.8.0 in /webui ([a9cf0ca](https://github.com/Feramance/Torrentarr/commit/a9cf0ca3f7b3ba5cf8bafe2042c63430710f74ab))
- build(deps-dev): bump @tailwindcss/postcss from 4.3.4 to 4.3.5 in /webui ([e754d6c](https://github.com/Feramance/Torrentarr/commit/e754d6ce0ce636bc2b471c3926215b0413de43c7))
- build(deps-dev): bump @vitest/coverage-v8 from 5.0.5 to 5.1.0 in /webui ([ada4c62](https://github.com/Feramance/Torrentarr/commit/ada4c62bce596441d72dd165e067dd6c5c010c25))
- build(deps-dev): bump @vitejs/plugin-react from 6.1.2 to 6.3.0 in /webui ([003457e](https://github.com/Feramance/Torrentarr/commit/003457e225d45141161bc82161bfd48199b7dfe2))
- build(deps-dev): bump msw from 2.15.0 to 3.0.5 in /webui ([d8466fa](https://github.com/Feramance/Torrentarr/commit/d8466fa3e822394533811694697d8670644a19f7))
- Harden tracker settings and Hit & Run protection ([c115d17](https://github.com/Feramance/Torrentarr/commit/c115d1730e0c82f955e0c738e7842d85eb2631dc))
- Organize tracker settings into a compact list ([fb873e6](https://github.com/Feramance/Torrentarr/commit/fb873e67ea8013f6cdd9c7f99925e5baabcb5a84))
- Defer torrent imports during active rechecks ([b2c7394](https://github.com/Feramance/Torrentarr/commit/b2c73941dc36b3daca2e14fb3576fe1f1a6f0f52))
- Address PR 563 review findings and release validation ([0b1f31c](https://github.com/Feramance/Torrentarr/commit/0b1f31ceba5b01121daf9d5332c965af7307fb0f))
- Restore instance summaries and fix settings scroll ([4e57fc6](https://github.com/Feramance/Torrentarr/commit/4e57fc6c1e2bd78136c115c504f9c7be904b4a51))
- Polish Settings and Maintenance console UI ([a123735](https://github.com/Feramance/Torrentarr/commit/a123735471439fbbd2d0103a96b8fafce64dfe16))
- Reorganize Settings and Maintenance navigation ([fc8976b](https://github.com/Feramance/Torrentarr/commit/fc8976be65d0bcd7cd155af515400a4e412a2882))
- Identify development builds by commit ([07bb134](https://github.com/Feramance/Torrentarr/commit/07bb13487adf1a3d80631606d02cbdc82bcb062b))
- Reconcile pre-scan imports and surface actionable migration issues ([af26a1f](https://github.com/Feramance/Torrentarr/commit/af26a1fb71b93c31923cfc95e1b3f3aa627c6a2d))
- Use bump2version for PR builds ([a25a43d](https://github.com/Feramance/Torrentarr/commit/a25a43d6fef6e12303a74735d126fa9e1a31446a))
- Allow local Compose builds to set the PR version ([a7dafa8](https://github.com/Feramance/Torrentarr/commit/a7dafa8cbeaa572228461c22e991a82c4fb78ebb))
- Verify import isolation through public readiness checks ([56633d8](https://github.com/Feramance/Torrentarr/commit/56633d804e4e31c984e22ba3170d3257b61129e6))
- Stamp PR Docker images with the workflow build version ([a676f6e](https://github.com/Feramance/Torrentarr/commit/a676f6e95ff859c6106c165a419ce4e30763f171))
- Address import and tracker protection review findings ([b3cbfed](https://github.com/Feramance/Torrentarr/commit/b3cbfed244ee0358f816b6dc850556b3847a5869))
- Gate Docker publishing on the permission smoke test ([8603b97](https://github.com/Feramance/Torrentarr/commit/8603b97a50d974d60ca2d84124b22d6bc50b5f86))
- Run Docker smoke test alongside build matrix ([32f6e7c](https://github.com/Feramance/Torrentarr/commit/32f6e7c4a9d11d93e32674c896c89c25e873621f))
- Refine operational issues and link to configuration fixes ([95d9bb4](https://github.com/Feramance/Torrentarr/commit/95d9bb46de60bc74e5f07476e3306accf5fdb03b))
- Parse Arr history dates invariantly ([a4c3fbc](https://github.com/Feramance/Torrentarr/commit/a4c3fbc986ed60325478bcced2e32ae5bdcbbcbf))
- Restore config state after dedicated logging test host ([3dfc873](https://github.com/Feramance/Torrentarr/commit/3dfc8738ff78ade0bd861edf1b593744c1756ad2))
- Bump Microsoft.Extensions.FileProviders.Embedded from 10.0.13 to 10.0.14 (#571) ([0115f07](https://github.com/Feramance/Torrentarr/commit/0115f07659c839cf6d4bafebb4c1d9c6c13f3feb))
- Isolate Host logging integration test ([f2fc058](https://github.com/Feramance/Torrentarr/commit/f2fc058a442e83c4b7aba333576eba590e3664dd))
- Isolate Host logging integration test ([f5373dd](https://github.com/Feramance/Torrentarr/commit/f5373dde5f4f5e3d1f43b5646e373f4f404bf209))
- Unify WebUI theme styling and anchor Display popup ([2225ba9](https://github.com/Feramance/Torrentarr/commit/2225ba939d97be86fc236cea7a8732968011f8ff))
- Isolate Host logging integration test ([10820d4](https://github.com/Feramance/Torrentarr/commit/10820d4662d0d17b941610f96e3d224859d875e6))
- Bump Swashbuckle.AspNetCore from 10.3.0 to 10.3.1 (#574) ([95b1620](https://github.com/Feramance/Torrentarr/commit/95b1620c5c1b1ebd331a3548ae97b1534dd3826f))
- build(deps-dev): bump autoprefixer from 10.6.1 to 10.6.2 in /webui (#567) ([5152f74](https://github.com/Feramance/Torrentarr/commit/5152f746de40ed5347ad29f9a7a7340e4ce439c1))
- Isolate Host logging integration test ([8076cc6](https://github.com/Feramance/Torrentarr/commit/8076cc61cf1feeef45dae7a14e97f65c787e9b84))
- Keep torrent removal warnings active until recovery ([5cb8ccb](https://github.com/Feramance/Torrentarr/commit/5cb8ccbaf0714c1b42cacb7c7b160e17c93ba5df))
- Harden torrent cleanup and activity reporting ([56f0b7c](https://github.com/Feramance/Torrentarr/commit/56f0b7c892353efff72d8de1aea6b57c7c139299))
- Show hovered transfer data in place of latest interval ([89a80b5](https://github.com/Feramance/Torrentarr/commit/89a80b5724967089fccbcbd6da63fbc681eaa7b2))

---

## v6.20.0-1 (2026-11-04)

### Bug Fixes
- Fix PR validation drift and sanitize maintenance request logs ([32e87d4](https://github.com/Feramance/Torrentarr/commit/32e87d4cd2dac3f96adea6d6e33b2a1918f62dda))
- Fix logging dependency downgrade with EF Core 10.0.14 ([6af3d6d](https://github.com/Feramance/Torrentarr/commit/6af3d6d9d5e7c80bb02be7905833b414059d9a9b))
- fix: redact cached torrent issue metadata ([7aa9b06](https://github.com/Feramance/Torrentarr/commit/7aa9b06393178e55d790a4b68c3d4b6528b4eabe))
- fix: identify affected torrents and remove duplicate category cards ([d59685f](https://github.com/Feramance/Torrentarr/commit/d59685f9ae7915cfe1491dad053b01c7efc2d0f1))
- fix: sanitize request values before logging ([2cae92a](https://github.com/Feramance/Torrentarr/commit/2cae92a92137cade98760bb9a9a895eb52988273))
- fix: make recycling opt-in and explain operational failures ([f3e5cae](https://github.com/Feramance/Torrentarr/commit/f3e5caecf45654a27f9aea81491daa0d7613b9a9))
- fix: forward reconnect attempts on transient failures and strengthen regression assertions ([422b65b](https://github.com/Feramance/Torrentarr/commit/422b65b19d35a8be974d0d2f5af516a1cb26d0d7))
- fix: restore .NET formatting and correct unavailable-media test naming ([2563b3a](https://github.com/Feramance/Torrentarr/commit/2563b3ae5564458f4f63ce8a94d889b4b347443b))
- fix: propagate client reconnect requests to Arr worker auth caches ([5fb1bc9](https://github.com/Feramance/Torrentarr/commit/5fb1bc9f01e2529baacdab1c1852e2e5c0dc40a6))
- fix: address PR 546 review findings and ANSI log test regressions ([3d63ca0](https://github.com/Feramance/Torrentarr/commit/3d63ca0b814d5ee2f59800dbc4640be2a2939046))
- fix: import eligible media while retaining H&R-protected metadata sidecars ([28d663b](https://github.com/Feramance/Torrentarr/commit/28d663baa92ec8a2abe52708f2c4e07916cceffe))
- fix: import ForwardedHeadersOptions namespace for trusted-proxy configuration ([9e83bf2](https://github.com/Feramance/Torrentarr/commit/9e83bf203e52448000ef508a062db62755915d12))
- fix: recover from missing deploy-hashed lazy-loaded frontend chunks ([17502e6](https://github.com/Feramance/Torrentarr/commit/17502e6ea4daff08f9ad17e2136baf3bae0c80cf))
- fix: explicitly trust configured reverse proxies for forwarded headers ([45389f7](https://github.com/Feramance/Torrentarr/commit/45389f76182db70ea2769401eb2bee70968fdc5c))
- fix: avoid local variable shadowing in intent-specific deletion validation ([ade755b](https://github.com/Feramance/Torrentarr/commit/ade755b3762e8c33c09a95074b6c309ae01e25c4))

### Documentation
- docs: refresh native cleanup and inspection API contract ([b950456](https://github.com/Feramance/Torrentarr/commit/b950456ecda1167933441b85c80bb924844d0f73))

### Maintenance
- Preserve maintenance recovery, scan counts, and runtime logging during retries ([eded915](https://github.com/Feramance/Torrentarr/commit/eded915197508dfd26f093b62d29ec8a239b38bb))
- Keep updater process fixture compatible with multicall coreutils ([d54c822](https://github.com/Feramance/Torrentarr/commit/d54c8223da98bd690f074044e6177c06d9ca206e))
- Improve torrent scheduling, maintenance safety, and diagnostics ([f138e06](https://github.com/Feramance/Torrentarr/commit/f138e06e08e712cdf16dafb8b73127f163e18f97))
- Widen configuration dialogs and pin torrent summary on desktop ([d3a5101](https://github.com/Feramance/Torrentarr/commit/d3a5101ed6ef8b3c19b0df14fb194c1872d0fb3e))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.13 to 10.0.14 ([193bfcf](https://github.com/Feramance/Torrentarr/commit/193bfcfc036a5cd59c0524da5d798679ff20b1d1))
- Bump Microsoft.EntityFrameworkCore from 10.0.13 to 10.0.14 ([6243fb9](https://github.com/Feramance/Torrentarr/commit/6243fb9635042de1a0c95bc747844d68d70c9bdb))
- build(deps-dev): bump @types/react-dom from 19.2.3 to 19.3.0 in /webui ([38991cc](https://github.com/Feramance/Torrentarr/commit/38991cc2e994f2a1395ec49eb11f9aa836c01d7d))
- build(deps-dev): bump postcss from 8.5.31 to 8.5.32 in /webui ([2989ae7](https://github.com/Feramance/Torrentarr/commit/2989ae722939d55acb0267180d3527e92c87e8e4))
- build(deps-dev): bump jsdom from 30.1.1 to 30.1.3 in /webui ([9431874](https://github.com/Feramance/Torrentarr/commit/9431874f3f94fe4a3490918c6440ace17eb80f5d))
- build(deps): bump @melloware/react-logviewer in /webui ([a1e83c7](https://github.com/Feramance/Torrentarr/commit/a1e83c771c651c07e884ea3433571e1b04af45ca))
- test: retry macOS HTTP listener port collisions ([42b0b79](https://github.com/Feramance/Torrentarr/commit/42b0b7924a3cfc8593f47da5123b0dba4499bca0))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.13 to 10.0.14 ([f19ca20](https://github.com/Feramance/Torrentarr/commit/f19ca20b3d56c78edcb68d4102f43c5e56ee3d58))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.13 to 10.0.14 ([da94b4e](https://github.com/Feramance/Torrentarr/commit/da94b4e64d894350983ed7efe44ae5fcfd7fd531))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.13 to 10.0.14 ([e114097](https://github.com/Feramance/Torrentarr/commit/e114097435c19aa383c8463b00a11ba2fffa592e))
- build(deps): bump @mantine/hooks from 9.6.1 to 9.7.4 in /webui ([aab7b35](https://github.com/Feramance/Torrentarr/commit/aab7b35ebdd8971c0da37f7acf190c5687cf3b39))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([39e9da8](https://github.com/Feramance/Torrentarr/commit/39e9da84fbf9612295f6b91706dd2d5d620e38a8))
- refactor(webui): simplify supported ANSI code assertions ([14ea161](https://github.com/Feramance/Torrentarr/commit/14ea16160e34461191f87018172e51615c99c14a))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([aa7abc6](https://github.com/Feramance/Torrentarr/commit/aa7abc666acb342daf97e4e3eb8d014e8025d9d4))
- fix(webui): use ANSI colours supported by react-logviewer ([f94be40](https://github.com/Feramance/Torrentarr/commit/f94be409a0a68121c92b3a4e6b0e5c588dc8854a))
- test: retry ephemeral HTTP listener port collisions in parallel CI ([7e39420](https://github.com/Feramance/Torrentarr/commit/7e394209f959e5e9ea82a83c76b5aa956b5bf74c))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([639f844](https://github.com/Feramance/Torrentarr/commit/639f84443dfa9924f2bc65e91284be5fcbf56b74))
- test(webui): strip ANSI in log viewer mock without forbidden control regex ([2f27220](https://github.com/Feramance/Torrentarr/commit/2f27220a1d2c910bc01f64884149a9eb4264efbb))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([b7f1e08](https://github.com/Feramance/Torrentarr/commit/b7f1e08458092f80dbcffce548deab68554adae9))
- fix(webui): resolve formatter and regression-test lint errors ([07285fb](https://github.com/Feramance/Torrentarr/commit/07285fb85864184584b68339c0efdaae6ce2b6b7))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([0bae84d](https://github.com/Feramance/Torrentarr/commit/0bae84d519e5841cc7b885836e0619b26732e575))
- fix(webui): highlight log message tokens and align formatter regression tests ([b444f10](https://github.com/Feramance/Torrentarr/commit/b444f10224115cc06913aebf862913c6804f7168))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([684396c](https://github.com/Feramance/Torrentarr/commit/684396c2d7cf9c6b4f4d05e739cdd0cf27e1a5c4))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([76755bb](https://github.com/Feramance/Torrentarr/commit/76755bb486db02d7ab4e10058f8464e7bec18d85))
- test(webui): cover compact log prefixes and severity highlighting ([9abf715](https://github.com/Feramance/Torrentarr/commit/9abf715d516014d48e34101c7ff342ba99b89876))
- fix(webui): compact padded log source labels and colour log fields independently ([dbbe777](https://github.com/Feramance/Torrentarr/commit/dbbe7773a2b692cd4a1d20223a2b51c4811f4919))
- [pre-commit.ci] auto fixes from pre-commit.com hooks ([04e17bc](https://github.com/Feramance/Torrentarr/commit/04e17bc637818024fa15397e0ce1697cd13a201c))
- style: fix .NET format findings in removal safety regression coverage ([77888a5](https://github.com/Feramance/Torrentarr/commit/77888a5e7c1649edc8ee48aba47d05e21730c057))
- style: fix .NET format findings in removal safety regression coverage ([25b973f](https://github.com/Feramance/Torrentarr/commit/25b973fee58f6dcd3d70eeb8fec2cd3e977a29b9))
- style: fix .NET format findings in removal safety regression coverage ([2556ec3](https://github.com/Feramance/Torrentarr/commit/2556ec33f1a97132f17027ce64538da1cab6fa47))

---

## v6.19.4-1 (2026-10-30)

### Bug Fixes
- [patch] fix: isolate release automation branches per workflow attempt ([a5d623c](https://github.com/Feramance/Torrentarr/commit/a5d623ce0f1462ea7cb0212071e6646e8b593821))
- fix: preserve all Sonarr queue rows and durable replacement intent ([3b25162](https://github.com/Feramance/Torrentarr/commit/3b25162ebe93763cd3817779cc28bcc89efa384b))
- fix: resolve preparation issues after verified profile restoration ([b488574](https://github.com/Feramance/Torrentarr/commit/b488574d7c30fb898add0998914aa05f5acd93fd))
- fix: unify service logs and restore readable diagnostics ([20daf4e](https://github.com/Feramance/Torrentarr/commit/20daf4e1e6d423bd49bbc10362e5b9b3f35554e4))
- fix: reconcile processing issues after verified torrent removal ([40bd830](https://github.com/Feramance/Torrentarr/commit/40bd830188e6c75566ea2df9e1a4210c98dc0363))
- fix: propagate seeding maintenance failures before reporting recovery ([b9775bb](https://github.com/Feramance/Torrentarr/commit/b9775bb5ba82935f6b4343027f0810acc51f6633))
- fix: isolate torrent failures and correct operational issue reporting ([b8f87dd](https://github.com/Feramance/Torrentarr/commit/b8f87ddff30ecb3644f8b419968536192126dcd7))
- fix: match share-limit requests to qBittorrent versions ([2b52163](https://github.com/Feramance/Torrentarr/commit/2b5216339e5d4bf2d2d1b4be126bd8bb2e36829e))
- fix: retain bounded version fallback during transient failures ([ff683ca](https://github.com/Feramance/Torrentarr/commit/ff683cac641b66698c442d97a180323fe322f362))
- fix: refresh client versions and preserve torrent failure reports ([05f8093](https://github.com/Feramance/Torrentarr/commit/05f8093889533016420f5a4498d243a46b4b1469))
- fix: retain search pacing across worker cycles ([ca4209d](https://github.com/Feramance/Torrentarr/commit/ca4209d23a29afd60528e503020c1680d30bee8a))
- fix: preserve qBittorrent compatibility and prevent search timeouts ([a915123](https://github.com/Feramance/Torrentarr/commit/a9151232d5f03181d2bbfe67e3f35cd52f90bb66))
- fix: preserve automation recovery and surface operational issues ([3d13d06](https://github.com/Feramance/Torrentarr/commit/3d13d0693fa1c456a87a93e022a68f60f56ba8b0))

### Maintenance
- test: unmount logs view before removing EventSource stub ([4ece740](https://github.com/Feramance/Torrentarr/commit/4ece740c4b43ea0e9723fbf8d8a39fdc83bd23cc))
- test: retry transient standalone host fixture cleanup race ([6c68d8b](https://github.com/Feramance/Torrentarr/commit/6c68d8b086dad5570658e2f9bcd8a51932dcf740))
- test: fix expression tree predicates and format Sonarr regressions ([559c8fd](https://github.com/Feramance/Torrentarr/commit/559c8fd28941c4871a82bb8d8894c366f1eed214))
- test: ensure failed retry persistence cannot remove Sonarr queue rows ([209d22d](https://github.com/Feramance/Torrentarr/commit/209d22dbc31d71a27cffbf45e935321ccb2f7c90))
- test: use valid multiline raw strings for Sonarr queue fixtures ([afc6050](https://github.com/Feramance/Torrentarr/commit/afc60508021ed27da096f1477e35e6c0dfb6549a))
- test: scope maintenance selection to the active popup ([e4f7e37](https://github.com/Feramance/Torrentarr/commit/e4f7e374e24ed8a5707150ae79ebf6436bf52e28))
- test: verify search spacing with the injected clock ([0a74348](https://github.com/Feramance/Torrentarr/commit/0a74348d522ff3176b5113780a834a297aad4eb0))

---

## v6.19.3-1 (2026-10-29)

### Bug Fixes
- fix: preserve qBitrr durations during storage migration ([f756d86](https://github.com/Feramance/Torrentarr/commit/f756d86b8021889e3eefb13a04069442c36a7cec))

### Maintenance
- test: isolate qBitrr storage environment aliases ([370ad7e](https://github.com/Feramance/Torrentarr/commit/370ad7ea75b465a350a9ee5ea0c92f890ff5b6c9))

---

## v6.19.2-1 (2026-10-29)

### Features
- feat: add configuration-aware Sonarr search modes ([67f6e8a](https://github.com/Feramance/Torrentarr/commit/67f6e8adf3249eca1831e4b114e517c8c38f5e44))

### Bug Fixes
- fix: continue deferred Sonarr searches and restore temporary profiles ([fb69ffd](https://github.com/Feramance/Torrentarr/commit/fb69ffd76d60b76e4bd76fe6c16e3ef0922ce757))
- fix: retain Sonarr retries and restrict special search scopes ([da08730](https://github.com/Feramance/Torrentarr/commit/da08730a7df36259670f82b74eccc950e7dd1101))

---

## v6.19.1-1 (2026-10-26)

### Features
- feat: simplify torrent maintenance with durable recovery and protection ([f41de5b](https://github.com/Feramance/Torrentarr/commit/f41de5b1da804c2d01f501df3c240ee2b03f3b7d))

### Bug Fixes
- fix: preserve shared-storage budgets and healthy recovery imports ([bcf625e](https://github.com/Feramance/Torrentarr/commit/bcf625e92f3e92d8003f2b495347bf388aa8e799))
- fix: validate protection evidence and separate repair budgets ([7d10e62](https://github.com/Feramance/Torrentarr/commit/7d10e62e3e2cf5b0e0fa0fe5dbcfb281211081de))
- fix: retain maintenance clearance and finish recovery claims ([73ce73e](https://github.com/Feramance/Torrentarr/commit/73ce73e9498df708a3f50ef26002cf105258b4ee))
- fix: close shared-storage and recheck review gaps ([dca1588](https://github.com/Feramance/Torrentarr/commit/dca158816d7f21a410fd8a285afb3961373d6eea))
- fix: address maintenance review findings and CI failures ([6c93e3f](https://github.com/Feramance/Torrentarr/commit/6c93e3f5be67c46ab24ec2450a21d682d4a93566))

### Maintenance
- fix(deps): resolve undici and zod security advisories ([195614a](https://github.com/Feramance/Torrentarr/commit/195614a3a47be60667a3c9b2e289ef70a180ecaa))
- test: isolate configuration environment and complete worker fixture ([ab6c831](https://github.com/Feramance/Torrentarr/commit/ab6c831a2dcffcacea797bc8e0690c3839591b87))

---

## Unreleased

### Safety
- Gate every removal on effective age, incomplete-torrent stalled grace, enabled removal policy, ordinary seeding limits, and HnR. Revalidate candidates before deletion; block protected removals in Manage previews.
- Require HnR clearance for Arr error cleanup, post-import invalid-media cleanup, and excluded-file deletion. Recheck clearance before recycling and client removal, with rollback on changed clearance. Missing protection services preserve torrents and files.

## v6.19.0-1 (2026-10-26)

### Features
- feat: adopt canonical qBitrr WebUI with Torrentarr contract adapters ([8034a72](https://github.com/Feramance/Torrentarr/commit/8034a72dc3ee5693cf38bcc64b25f52e4cf89858))
- feat: overhaul WebUI for qBitrr parity ([9b2b7f3](https://github.com/Feramance/Torrentarr/commit/9b2b7f3f5d06746d907699d96c3d2b8bbd4cb9f6))

### Bug Fixes
- fix: hide Arr configuration dialog when tab is inactive ([1274576](https://github.com/Feramance/Torrentarr/commit/1274576030d1f4f30be28e7cecd341cbb89cc7a0))
- fix: coordinate renamed worker snapshots and IPv6 navigation ([397030a](https://github.com/Feramance/Torrentarr/commit/397030a3b34b7cf89ffd5ef293548f05c7dab251))
- fix: wait for live WebUI listener before navigation ([c8c9e6b](https://github.com/Feramance/Torrentarr/commit/c8c9e6b624e8bd7ed3b250fbb20ddfe56d013a35))
- fix: acknowledge configuration after busy worker cycles ([794505a](https://github.com/Feramance/Torrentarr/commit/794505a590503a389944fcc1f8da120d399253f2))
- fix: complete config acknowledgments and stabilize lifecycle tests ([504420e](https://github.com/Feramance/Torrentarr/commit/504420e43b82d6977e3e9f6c15f0192d3262ca8a))
- fix: resolve live configuration reviews and cross-platform tests ([10a7a82](https://github.com/Feramance/Torrentarr/commit/10a7a820688552901770d01baaa6870ea7515e68))
- fix: address WebUI PR review findings ([a028afa](https://github.com/Feramance/Torrentarr/commit/a028afa2afca9f0bae48bb028e508905a62fff65))
- fix: publish maintenance configuration without waiting for worker cycles ([b29f764](https://github.com/Feramance/Torrentarr/commit/b29f7644a1b141a573a55de12db84b8cff802c63))
- fix: treat torrent clients equally in configuration ([d016ce2](https://github.com/Feramance/Torrentarr/commit/d016ce2807017317afef9ff021f6f4cfb2c03972))
- fix: reject HTML posters and recover invalid thumbnail caches ([c234b28](https://github.com/Feramance/Torrentarr/commit/c234b285ca469b9d20d75b659469908a46e70f29))
- fix: omit Arr-managed categories from process client cards ([7516154](https://github.com/Feramance/Torrentarr/commit/7516154696f1ab88c959a78c3a8b4eff9f336cc8))

### Maintenance
- fix(deps): align Vitest coverage provider with runner ([20e0265](https://github.com/Feramance/Torrentarr/commit/20e0265d19e787b9b64e22c309602720c1bd8ae4))
- Bump RestSharp from 114.0.0 to 114.1.0 ([700f46d](https://github.com/Feramance/Torrentarr/commit/700f46da466c985d2cd920fe9d462d0bdc971b41))
- Bump Microsoft.NET.Test.Sdk from 18.10.1 to 18.11.0 ([1a47cf2](https://github.com/Feramance/Torrentarr/commit/1a47cf2846d3d86c9eeaf723b9ebb39fb3eb5318))
- Bump Microsoft.Extensions.Hosting from 10.0.12 to 10.0.13 ([6f6c9b5](https://github.com/Feramance/Torrentarr/commit/6f6c9b591b870d2e57d08677fc58ceba953d9648))
- Bump Microsoft.Extensions.FileProviders.Embedded from 10.0.12 to 10.0.13 ([0fa2e70](https://github.com/Feramance/Torrentarr/commit/0fa2e707e2737730b241489db00febf928c0a906))
- Bump Microsoft.EntityFrameworkCore.Sqlite from 10.0.12 to 10.0.13 ([627837a](https://github.com/Feramance/Torrentarr/commit/627837a87d3ca6376e633ab9e3d7598b3b13260f))
- build(deps-dev): bump vite from 8.3.4 to 8.3.5 in /webui ([aa7990f](https://github.com/Feramance/Torrentarr/commit/aa7990f48294299ad13989914e2fd8cd2d6a93eb))
- build(deps-dev): bump vitest from 5.0.3 to 5.0.5 in /webui ([3db9155](https://github.com/Feramance/Torrentarr/commit/3db915586767294f347f845df6e346fca8ea196a))
- build(deps-dev): bump postcss from 8.5.29 to 8.5.31 in /webui ([c4763d0](https://github.com/Feramance/Torrentarr/commit/c4763d071d4ccf89835d9d4dce0cd6fb581da817))
- build(deps-dev): bump @testing-library/user-event in /webui ([01cbe3e](https://github.com/Feramance/Torrentarr/commit/01cbe3e859c958e4adc9991541aa32b7949bd47a))
- build(deps): bump actions/setup-python from 7.0.0 to 7.1.0 ([c29143d](https://github.com/Feramance/Torrentarr/commit/c29143df4d394a8f7113de631513a18225ac0b53))
- build(deps): bump @tanstack/react-table from 9.2.8 to 9.3.1 in /webui ([2fa0e21](https://github.com/Feramance/Torrentarr/commit/2fa0e21d255b42e5ce28b639235bb0fad58cdf00))
- build(deps-dev): bump vite ([0980d23](https://github.com/Feramance/Torrentarr/commit/0980d23cdf5d07098eec372abe0948bdc5ad43d1))
- test: align config endpoint checks with the maintenance schema ([0f5c809](https://github.com/Feramance/Torrentarr/commit/0f5c809212026ab2df7e0ed02d67fb3037f9e101))
- fix(deps): provide the TypeScript 6 API alongside the native compiler ([1d29d75](https://github.com/Feramance/Torrentarr/commit/1d29d75b2f6079f2686ac6a505e4e24b54c53bc6))
- fix(deps): keep React DOM aligned with React ([f0ab2e1](https://github.com/Feramance/Torrentarr/commit/f0ab2e1abcdf36ed28de7093752cf10aedef5bee))
- build(deps-dev): bump typescript from 6.0.3 to 7.0.2 in /webui ([ab3961c](https://github.com/Feramance/Torrentarr/commit/ab3961ce5fa19289e4d8b00088eb07a70ec7f20e))
- build(deps-dev): bump @types/node from 26.6.3 to 26.6.5 in /webui ([3e629f5](https://github.com/Feramance/Torrentarr/commit/3e629f579bec73bf794b4d33d839a7d292eb4070))
- build(deps): bump react and @types/react in /webui ([4d17b42](https://github.com/Feramance/Torrentarr/commit/4d17b42212ff374ecc9cb111ccd2d3c4dc3d311b))
- fix(deps): align worker logging abstractions with EF Core ([4a8672b](https://github.com/Feramance/Torrentarr/commit/4a8672b5998a54cdf4f338966789bcd538898073))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.12 to 10.0.13 ([94018c1](https://github.com/Feramance/Torrentarr/commit/94018c1b10e50188e5c4c39ebe6369b1b86d0d53))
- Bump Microsoft.EntityFrameworkCore from 10.0.12 to 10.0.13 ([db5a4c7](https://github.com/Feramance/Torrentarr/commit/db5a4c77ccc541ce76e6c536e130429627bb288c))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.12 to 10.0.13 ([18772ea](https://github.com/Feramance/Torrentarr/commit/18772ea395a686421ca35e252adede53e23ae1eb))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.12 to 10.0.13 ([133abf2](https://github.com/Feramance/Torrentarr/commit/133abf2886912ccd4bb62ba8ea39fb66b3c9d749))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.12 to 10.0.13 ([2a90777](https://github.com/Feramance/Torrentarr/commit/2a90777c1821414efd5452fd67debbce908e0b20))
- build(deps): bump immer from 11.1.18 to 11.1.21 in /webui ([3cd1cd7](https://github.com/Feramance/Torrentarr/commit/3cd1cd74a086c06f2b7f433a92085cc733435b06))
- build(deps-dev): bump eslint-plugin-react-refresh in /webui ([7958404](https://github.com/Feramance/Torrentarr/commit/795840439dfa62c093718c06fb0df7d7510c4626))

---

## v6.18.0-1 (2026-10-16)

### Features
- feat: discover Sonarr API versions and support v5 ([d41e8f3](https://github.com/Feramance/Torrentarr/commit/d41e8f3f25552fa1ba2d2c2a8b7cd3d7a24f1137))

### Bug Fixes
- fix: treat Sonarr poster discovery failures as cache misses ([a4f26fb](https://github.com/Feramance/Torrentarr/commit/a4f26fb5eb0079c87d6f745d4d89860b09b59d8a))
- fix: handle empty legacy Sonarr API discovery responses ([6dbfe78](https://github.com/Feramance/Torrentarr/commit/6dbfe7808b287185d7c52be3a18ef6657e0fd54c))
- fix: let Sonarr import service control replacement searches ([620525e](https://github.com/Feramance/Torrentarr/commit/620525e941032e82217b2e35c5e234171891cb0b))
- fix: retain unmatched Sonarr queues and honor re-search mode ([b561fd3](https://github.com/Feramance/Torrentarr/commit/b561fd3cb1c4942e7e4929f9ad134aeb6b1487da))
- fix: support early Sonarr v5 removal flags and preserve poster fallback ([1bfada1](https://github.com/Feramance/Torrentarr/commit/1bfada149b2327bcd1a444200db01041a344550f))

### Documentation
- docs: list Sonarr v5 support in README and guides ([60c1804](https://github.com/Feramance/Torrentarr/commit/60c18040e6311d1ee1e9c7278752e63e93cbb439))

---

## v6.17.0-1 (2026-10-15)

### Bug Fixes
- Fix data path provenance, Arr history renames and maintenance refresh cost ([6b39381](https://github.com/Feramance/Torrentarr/commit/6b39381ce74e2374f9bb1ddfe3fb07deac041979))
- Fix maintenance file-reference checks and rename recovery review findings ([ffc7a2e](https://github.com/Feramance/Torrentarr/commit/ffc7a2e1073fe1f0b11c509aff6223c4b85afcba))
- Fix frontend dependency denial-of-service vulnerabilities ([a77c4ca](https://github.com/Feramance/Torrentarr/commit/a77c4ca2c9f62042cba677f35aaff61ee73c342c))
- Fix PR review findings in config renames and free-space safety ([4505ddd](https://github.com/Feramance/Torrentarr/commit/4505ddd0017e71f3d3da2a51e82f5a3f9201551f))
- fix: isolate client failures and align seeding safety checks ([01e862d](https://github.com/Feramance/Torrentarr/commit/01e862df53e998de8c9326284955d240314fc860))
- fix: resolve maintenance safety and client rename review findings ([da085e6](https://github.com/Feramance/Torrentarr/commit/da085e6dc72edbdf809f130c037cb1f16b740d92))
- fix: address maintenance safety and standalone client review findings ([208b4ea](https://github.com/Feramance/Torrentarr/commit/208b4ea16e24454d2ec64a7a7c4a14df656f9bcf))
- fix: gate weekly releases on age and passing CI ([8318c70](https://github.com/Feramance/Torrentarr/commit/8318c707632dfa7ff7df22889c012e8c6089da83))
- fix: treat torrent clients equally and isolate request failures ([8640ff0](https://github.com/Feramance/Torrentarr/commit/8640ff04db29dffe2e6e80b63094815871a362a4))
- fix: embed UI manifest in Docker publishes ([7ea3ad7](https://github.com/Feramance/Torrentarr/commit/7ea3ad77719553d20e24a1683c3c258f89af358c))
- fix: harden maintenance and complete torrent client routing ([4d41158](https://github.com/Feramance/Torrentarr/commit/4d41158b5e15cac391c82f29e48d2d5011455a95))

### Maintenance
- Ignore disabled free-space clients and allow reload migrations ([c3262ca](https://github.com/Feramance/Torrentarr/commit/c3262cace12820c23af6663ccafa1035dd8906f9))
- Roll back rejected pause markers and exit informational commands early ([09feccf](https://github.com/Feramance/Torrentarr/commit/09feccfad75e7e65a8b4d945caa07e4ca1b2f006))
- Preserve uncertain deletions and recover free-space pause markers ([9627940](https://github.com/Feramance/Torrentarr/commit/962794053238dacdb3d85ce6e53dbfc71e5dfe2f))

---

## v6.16.1-1 (2026-10-12)

### Bug Fixes
- fix: release through classified PRs with built-in token ([ed7958b](https://github.com/Feramance/Torrentarr/commit/ed7958ba79860360876c25a59ff0af88e31a9b24))
- fix: keep release tests out of classifier discovery ([02f334e](https://github.com/Feramance/Torrentarr/commit/02f334e529c0cb6a7372154bb9907fb39617c843))
- fix: align release automation with qBitrr signed commits ([997aa0b](https://github.com/Feramance/Torrentarr/commit/997aa0b0cf37da1932d708201c6c5f4c15b60683))
- Fix migration version assertion and categories unmount handling ([0a354ab](https://github.com/Feramance/Torrentarr/commit/0a354ab30d11afe44efcc804996613295be75d7f))

### Maintenance
- Bump Polly from 8.7.0 to 8.8.0 ([0528bf6](https://github.com/Feramance/Torrentarr/commit/0528bf685628fe77ce95516d775617627a6f56ea))
- build(deps): bump @tanstack/react-table from 9.2.4 to 9.2.8 in /webui ([4c7445e](https://github.com/Feramance/Torrentarr/commit/4c7445eddb2bdc6517946c0be7a97c83d4c8ff2d))
- build(deps-dev): bump @vitejs/plugin-react from 6.1.1 to 6.1.2 in /webui ([bcc1f0b](https://github.com/Feramance/Torrentarr/commit/bcc1f0b58e32026ac37b5e750ba549ac5e4d128c))
- build(deps-dev): bump @vitejs/plugin-react from 6.1.1 to 6.1.2 in /webui ([5dea9c4](https://github.com/Feramance/Torrentarr/commit/5dea9c41561a1e5e6cfefc48c93548fdd1a86505))
- build(deps-dev): bump @vitest/coverage-v8 from 4.1.11 to 5.0.3 in /webui ([0d65949](https://github.com/Feramance/Torrentarr/commit/0d65949ce471e067e8c01ee23abd59ceddc1b895))
- build(deps-dev): bump @vitest/coverage-v8 from 4.1.11 to 5.0.3 in /webui ([2776d79](https://github.com/Feramance/Torrentarr/commit/2776d79f2a7d8881ea671a81000a44aff5cdbe4a))
- build(deps-dev): bump postcss from 8.5.28 to 8.5.29 in /webui ([3946583](https://github.com/Feramance/Torrentarr/commit/39465838c03ed0222a8965f0e46e33dd86189a2a))
- build(deps-dev): bump source-map-js ([0346783](https://github.com/Feramance/Torrentarr/commit/0346783dd984637e751c7875cc22b3c82cb494fe))
- Bump xunit.runner.visualstudio from 4.0.0 to 4.0.1 ([5588f12](https://github.com/Feramance/Torrentarr/commit/5588f12d647e41228df9c740a12cf4bb4cad80d4))
- Bump Swashbuckle.AspNetCore from 10.2.3 to 10.3.0 ([e027441](https://github.com/Feramance/Torrentarr/commit/e027441ecb8db56a9032b4f9b703853e4b941871))
- Bump Moq from 4.20.72 to 4.21.0 ([4c8fafc](https://github.com/Feramance/Torrentarr/commit/4c8fafc7a475f0329786f7acd53f1ddedc090c9f))
- Bump Microsoft.NET.Test.Sdk from 18.9.0 to 18.10.1 ([477741c](https://github.com/Feramance/Torrentarr/commit/477741c1ccef63b892bc9e27b130dd0b03bc18c2))

---

## v6.16.0-1 (2026-10-11)

### Features
- [minor] Implement qBitrr parity and worker isolation (#480) ([ea993b6](https://github.com/Feramance/Torrentarr/commit/ea993b67840f84fa671eb48ef9331ab3ee7dc682))
- Add client-neutral torrent maintenance ([6118662](https://github.com/Feramance/Torrentarr/commit/6118662888bd43ba0b984f2fa244936b829625c6))

### Bug Fixes
- fix: align qBitrr 5.14.6 stalled delay semantics (#478) ([469cfe0](https://github.com/Feramance/Torrentarr/commit/469cfe06c3fb7a2c695212d8bb7f599aa28fc3a1))

### Maintenance
- fix(docker): honor PUID and PGID settings (#477) ([373e073](https://github.com/Feramance/Torrentarr/commit/373e073829744335e8b3880e77c66f0c6bd7255f))
- Bump Microsoft.Extensions.Configuration and Microsoft.Extensions.Configuration.Binder (#472) ([823307a](https://github.com/Feramance/Torrentarr/commit/823307a2611c547963125d634270857bbe775248))
- Bump Microsoft.Extensions.FileProviders.Embedded from 10.0.10 to 10.0.12 ([e71cc2c](https://github.com/Feramance/Torrentarr/commit/e71cc2ca1b8bb198299419f5b450e3b44dff461c))
- Bump Microsoft.Extensions.Options and Microsoft.Extensions.Options.DataAnnotations ([62ae6ab](https://github.com/Feramance/Torrentarr/commit/62ae6abd16c9bc57eb40472093a39c40409b59c8))
- build(deps): bump actions/checkout from 4 to 7 ([fd67c55](https://github.com/Feramance/Torrentarr/commit/fd67c55be9792163673345aee5637f98d4719308))
- build(deps): bump actions/upload-artifact from 4 to 7 ([1b40c82](https://github.com/Feramance/Torrentarr/commit/1b40c821b149d89eca7f066affd4f2156489656a))
- build(deps-dev): bump typescript-eslint from 8.70.0 to 8.71.0 in /webui ([93e0d73](https://github.com/Feramance/Torrentarr/commit/93e0d732e1ce425c6264e52b584af87aff7c41de))
- Bump Microsoft.Extensions.Hosting from 10.0.11 to 10.0.12 ([4d2ece9](https://github.com/Feramance/Torrentarr/commit/4d2ece9657980f048a0db4ec59d676d478282535))
- Bump coverlet.collector from 10.0.1 to 10.1.0 ([bbcaf8d](https://github.com/Feramance/Torrentarr/commit/bbcaf8d30f8f730e82253fdbb5a6f0be7f693536))
- build(deps-dev): bump globals from 17.12.0 to 17.13.0 in /webui ([aa2efed](https://github.com/Feramance/Torrentarr/commit/aa2efedb70dee499f43111b664140d6bacd7e227))
- build(deps): bump @mantine/core from 9.6.2 to 9.6.3 in /webui ([caf65c1](https://github.com/Feramance/Torrentarr/commit/caf65c1d96af267c91585b51dde1cf58bf88ce4f))
- build(deps-dev): bump autoprefixer from 10.5.4 to 10.6.1 in /webui ([0cdd046](https://github.com/Feramance/Torrentarr/commit/0cdd0468460e4ded3da9d10c63fd0c41aacf88bc))
- build(deps-dev): bump @types/node from 26.4.0 to 26.6.3 in /webui ([8ef9b45](https://github.com/Feramance/Torrentarr/commit/8ef9b45e4b8c00ad911009b474ec2308f2fd6557))

---

## v6.15.2-1 (2026-10-06)

### Bug Fixes
- Match qBitrr v5.14.6 stalled-delay sentinel semantics: `-1` is infinite grace and `0` is immediate cleanup.
- Migrate legacy `StalledDelay` values with a backup while preserving qBitrr 5.14.6+ configs.
- Keep independent percentage and slow-download cleanup active during infinite stalled grace.

## v6.15.1-1 (2026-10-03)

---

## v6.15.0-1 (2026-10-02)

### Features
- [minor] qBitrr v5.14.5-1 behavioral parity (#457) ([361c04d](https://github.com/Feramance/Torrentarr/commit/361c04df648f2c2d1ac836b725e328b6dcf3ce80))

### Maintenance
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.11 to 10.0.12 ([bf66b22](https://github.com/Feramance/Torrentarr/commit/bf66b22970e7aa5514f2bc416eacbd4aa9e78a7c))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.11 to 10.0.12 (#455) ([f051a57](https://github.com/Feramance/Torrentarr/commit/f051a576734ba50a6abfeda7ba973ef6985969c5))
- build(deps): bump @tanstack/react-table from 8.21.3 to 9.2.4 in /webui (#438) ([217a4f3](https://github.com/Feramance/Torrentarr/commit/217a4f384ac8634b8b3c74cedced67b5c82f6c3f))
- Bump Microsoft.EntityFrameworkCore from 10.0.11 to 10.0.12 (#452) ([dd15edd](https://github.com/Feramance/Torrentarr/commit/dd15edd63d94f5eefc09ee24a48b60fe86598b10))
- Bump Microsoft.AspNetCore.SpaServices.Extensions from 10.0.11 to 10.0.12 ([edbd8a4](https://github.com/Feramance/Torrentarr/commit/edbd8a450ee0834e93bfee259df65bd60ed550dd))
- build(deps): bump @mantine/core from 9.5.1 to 9.6.2 in /webui ([216780a](https://github.com/Feramance/Torrentarr/commit/216780ab5dfa49de82cf606e4b6b7e7a46886160))
- build(deps-dev): bump @vitejs/plugin-react from 6.1.0 to 6.1.1 in /webui ([eb37ef1](https://github.com/Feramance/Torrentarr/commit/eb37ef1e9d5096b88787b3f9660eea868264d90f))
- build(deps-dev): bump @testing-library/dom from 10.4.1 to 10.4.2 in /webui ([eeaca24](https://github.com/Feramance/Torrentarr/commit/eeaca24f094fcf41eee12d635548af158174e5f4))
- build(deps-dev): bump jsdom from 30.0.1 to 30.1.1 in /webui ([b215698](https://github.com/Feramance/Torrentarr/commit/b215698bbd92ceefb53dd53d3137039ce96f8859))
- build(deps-dev): bump vite from 8.2.2 to 8.3.0 in /webui ([d99d74a](https://github.com/Feramance/Torrentarr/commit/d99d74a0f58f4a8293843fb1a1224f24796b540b))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.11 to 10.0.12 ([e5330ab](https://github.com/Feramance/Torrentarr/commit/e5330ab76cbcdcd4299edf30b3532042c4ad87c2))
- build(deps): bump @mantine/dates from 9.5.1 to 9.6.1 in /webui ([74c5688](https://github.com/Feramance/Torrentarr/commit/74c56880517b11fdac8f878189149c84f3712d72))
- Bump FFMpegCore from 5.4.0 to 5.5.0 ([a54298d](https://github.com/Feramance/Torrentarr/commit/a54298d22e562793627054503f422bce3c11b2b1))
- build(deps): bump @mantine/hooks from 9.5.2 to 9.6.1 in /webui ([7d3cfea](https://github.com/Feramance/Torrentarr/commit/7d3cfeaf02748819e8d9fc42acb76fcd50ec3c64))
- Bump FluentAssertions from 8.10.0 to 8.11.0 ([7550b00](https://github.com/Feramance/Torrentarr/commit/7550b007a2caac3ce1e8e5260b19019acb9bf4e5))
- build(deps-dev): bump typescript-eslint from 8.68.0 to 8.70.0 in /webui ([e3fed5b](https://github.com/Feramance/Torrentarr/commit/e3fed5b8549a600adcdb2b07a9a8d54f090806b1))
- build: align Node version with jsdom 30 ([1c4f143](https://github.com/Feramance/Torrentarr/commit/1c4f14399eaf40962210742f0be65d80dd740772))
- build(deps-dev): bump jsdom from 29.1.1 to 30.0.1 in /webui ([146fce7](https://github.com/Feramance/Torrentarr/commit/146fce778883547e600606859bdf73f1f030d6ad))
- build(deps-dev): Bump @testing-library/jest-dom from 6.9.1 to 7.0.1 in /webui (#400) ([0e107c8](https://github.com/Feramance/Torrentarr/commit/0e107c8c0e7035a5631f2306f8ff1fc907b854a2))

---

## v6.14.6-1 (2026-09-11)

---

## v6.14.5-1 (2026-08-20)

### Bug Fixes
- fix: keep Arr timeouts in worker backoff (#390) ([fb0c981](https://github.com/Feramance/Torrentarr/commit/fb0c9810dda646c83477c19a1acd3d850217f554))
- fix: keep Arr timeouts in worker backoff (#390) ([5375472](https://github.com/Feramance/Torrentarr/commit/5375472f3916f40296bec4d8fdb5aa060517f603))

### Maintenance
- qBitrr 5.14.4-1 parity: stalledUP MaxSeedingTime clock and Sonarr HTTP skip (#389) ([4b0e910](https://github.com/Feramance/Torrentarr/commit/4b0e9100f667f0b795fb5115b836642881d688cd))

---

## v6.14.4-1 (2026-08-19)

Parity with qBitrr **v5.14.4-1** (Torrentarr schema **6.14.4**).

### Bug Fixes
- `MaxSeedingTime` is also met after Torrentarr has observed qBittorrent `stalledUP` for that many seconds (not `last_activity`). The first stalled loop never removes; leaving `stalledUP` or restarting Torrentarr resets the clock. Hit & Run still uses actual `seeding_time` / ratio and can block deletion of a long-stalled seed.
- Unmapped Arr HTTP errors (including 415 on Sonarr `GET /api/v3/episode`) skip that series instead of killing the worker. Transport failures abort remaining series. If every series episode fetch fails, sync is not treated as complete and the search loop backs off. SearchAgain episode prune skips when any series fetch fails so the library is not mass-deleted.
- [patch] qBitrr 5.14.3 parity: SearchByYear, ReSearch, WebUI schema/logs (#388) ([e5db230](https://github.com/Feramance/Torrentarr/commit/e5db2303108be89cdf2f8cb0c8eebce90e72d629))

---

## v6.14.3

Parity jump with qBitrr **v5.14.3-1** (Torrentarr schema **6.14.3**; no 6.13.x release).

### Features
- Readarr: `[Readarr-*]` config, API client, SQLite tables (including existing DBs), workers, and WebUI authors/books catalog
- `Settings.AutoUpdateChannel` (`latest` / `stable` / `nightly`); source/`dotnet run` builds never apply binaries
- Type-aware FileExtensionAllowlist defaults; Readarr ebook-only lists expand to include audiobooks

### Bug Fixes
- Retry qBit client init in Host and Workers instead of giving up permanently
- Tracker `-1`/unset no longer wipes positive Arr `SeedingMode` / CategorySeeding limits
- Isolate Lidarr/year-search candidate failures so one Arr type cannot stop the worker
- Parse fractional TOML durations (`1.5`, `1.5h`)
- Skip ffprobe for ebook/comic suffixes

### Documentation
- Pin parity matrix to qBitrr v5.14.3-1; keep 5.12.5–5.12.9 multi-instance rows as `partial`

## v6.12.5 (2026-08-17)

### Bug Fixes
- [patch] fix: Unraid/Docker operation and Radarr v6 docs (#387) ([966e791](https://github.com/Feramance/Torrentarr/commit/966e7916da6fd920b6c06761cfc667c6207ddcd5))

### Maintenance
- ci: add issue viability Cursor Automation for bug research and auto-fix PRs (#386) ([281e5c0](https://github.com/Feramance/Torrentarr/commit/281e5c08488a8ae773de125b173d28973c69a7a1))
- build(deps-dev): Bump typescript from 6.0.3 to 7.0.2 in /webui (#340) ([b98c06c](https://github.com/Feramance/Torrentarr/commit/b98c06cf34edaedd4e1955e7cbbe2a2da2292f3f))
- build(deps): Bump actions/setup-python from 6 to 7 (#360) ([2fa17b7](https://github.com/Feramance/Torrentarr/commit/2fa17b7e9b8c7381d55e8182d124a540c632f878))
- build(deps): Bump actions/setup-node from 6 to 7 (#341) ([e1a0625](https://github.com/Feramance/Torrentarr/commit/e1a06252860eba254e184e6cb02f82b954429b73))
- build(deps): Bump actions/setup-dotnet from 5.4.0 to 6.0.0 (#339) ([14ccb84](https://github.com/Feramance/Torrentarr/commit/14ccb84d512613aa959995297ebf5c7465ea2548))
- Bump xunit.runner.visualstudio from 3.1.5 to 4.0.0 (#384) ([c3eb076](https://github.com/Feramance/Torrentarr/commit/c3eb0767c8a52cb22def4088712984579f27bc51))
- build(deps-dev): Bump msw from 2.14.6 to 2.15.0 in /webui (#332) ([6a38dc5](https://github.com/Feramance/Torrentarr/commit/6a38dc5427499dd81999ebe065ae748b5661c9b6))
- Bump Microsoft.EntityFrameworkCore.Sqlite from 10.0.10 to 10.0.11 (#376) ([5b8c326](https://github.com/Feramance/Torrentarr/commit/5b8c326e8615c21eae2599423d1c68d648ddb8d6))
- build(deps-dev): Bump vitest from 4.1.9 to 4.1.10 in /webui (#336) ([3d1b79f](https://github.com/Feramance/Torrentarr/commit/3d1b79f5d9a3cc4b4a03200381870e675a4ce54e))
- build(deps-dev): Bump @vitejs/plugin-react from 6.0.2 to 6.0.3 in /webui (#322) ([b1225a9](https://github.com/Feramance/Torrentarr/commit/b1225a9c076478c2c05e8319906bdcb2342c8535))
- docs(openapi): regenerate spec from qBitrr master to fix CI drift check (#385) ([9e024e7](https://github.com/Feramance/Torrentarr/commit/9e024e757e1f7a24ad47a83ebc9b46488466e3b6))
- fix(import): finalize pending imports without file-filter gate; fail closed on Arr queue errors (#330) ([074d25e](https://github.com/Feramance/Torrentarr/commit/074d25e98acd461c80163385dd6c5b492968fcaa))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.10 to 10.0.11 (#375) ([81c257e](https://github.com/Feramance/Torrentarr/commit/81c257e477b370e2421d87dc20e96f6d85ca1c98))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.10 to 10.0.11 (#383) ([cad8061](https://github.com/Feramance/Torrentarr/commit/cad8061692e8cea68391780063a10fb7d3504556))
- Bump Microsoft.NET.Test.Sdk from 18.8.1 to 18.9.0 (#382) ([2b54fad](https://github.com/Feramance/Torrentarr/commit/2b54fad2a5af52b6b3bf0e2592944ac1b2861e03))
- Bump Microsoft.Extensions.Options and Microsoft.Extensions.Options.DataAnnotations (#381) ([3ee54af](https://github.com/Feramance/Torrentarr/commit/3ee54af4345dda8fe8af73662d5aa4bb3616072c))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.10 to 10.0.11 (#370) ([fd32d50](https://github.com/Feramance/Torrentarr/commit/fd32d509f63228f07ad4473cea2c3e2001ab4759))
- Bump Microsoft.Extensions.Hosting and Microsoft.Extensions.Logging.Abstractions (#379) ([3cc3403](https://github.com/Feramance/Torrentarr/commit/3cc3403607bc61eeb14536cdb2b7eb7fe139c946))
- Bump Microsoft.Extensions.Configuration from 10.0.10 to 10.0.11 (#377) ([1fe6897](https://github.com/Feramance/Torrentarr/commit/1fe6897c8bb93a245e05b9353ce872b3c88ddde4))
- Bump Microsoft.EntityFrameworkCore.Design from 10.0.10 to 10.0.11 (#374) ([c65bfc9](https://github.com/Feramance/Torrentarr/commit/c65bfc9d766b4e8818de67b2797c145300956026))
- Bump Microsoft.EntityFrameworkCore from 10.0.10 to 10.0.11 (#373) ([ff61873](https://github.com/Feramance/Torrentarr/commit/ff61873b9624971bbd329d5d02e0c057925ff132))
- Bump Microsoft.AspNetCore.SpaServices.Extensions from 10.0.10 to 10.0.11 (#372) ([69f084e](https://github.com/Feramance/Torrentarr/commit/69f084e29692dd023b389b4c3b10a0fa259d2cff))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.10 to 10.0.11 (#371) ([6d44f0a](https://github.com/Feramance/Torrentarr/commit/6d44f0a67d368a6e69ea9b7ab874a45d0321f6f4))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.10 to 10.0.11 (#369) ([18ec12a](https://github.com/Feramance/Torrentarr/commit/18ec12ac8f819e98d564f26bd3e1d7939d8f215d))
- build(deps-dev): Bump undici (#367) ([790ea52](https://github.com/Feramance/Torrentarr/commit/790ea52adf0e7dda66a6900215d1830604413049))
- Bump SQLitePCLRaw.bundle_e_sqlite3 from 3.0.4 to 3.0.5 (#366) ([f8a1be5](https://github.com/Feramance/Torrentarr/commit/f8a1be54ae72479bf519806103b0f5fa6379cde7))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.7 to 10.0.10 (#365) ([cfde767](https://github.com/Feramance/Torrentarr/commit/cfde767f9836084eb6f5f959120e11101184b2d9))
- Bump Microsoft.AspNetCore.Mvc.Testing from 10.0.9 to 10.0.10 (#345) ([b714814](https://github.com/Feramance/Torrentarr/commit/b714814e95a4bc9ad3efb44fdb239d88c9704a66))
- Bump SQLitePCLRaw.bundle_e_sqlite3 from 3.0.3 to 3.0.4 (#359) ([e463a91](https://github.com/Feramance/Torrentarr/commit/e463a919d4ddbbc7423fd567ae178ea41787b7d8))
- Bump Microsoft.Extensions.Configuration.Binder from 10.0.9 to 10.0.10 (#363) ([e64a8d4](https://github.com/Feramance/Torrentarr/commit/e64a8d41a253b6f89ddabf59f99b0292eaec00d3))
- build(deps-dev): Bump postcss (#362) ([41e3830](https://github.com/Feramance/Torrentarr/commit/41e3830aed891ef88135f126572834e779a3bcfc))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.5 to 10.0.10 (#361) ([cb554e9](https://github.com/Feramance/Torrentarr/commit/cb554e91b6d9104867b24ffebcb070ef56215d50))
- Bump Microsoft.NET.Test.Sdk from 18.7.0 to 18.8.1 (#358) ([ee5cc5d](https://github.com/Feramance/Torrentarr/commit/ee5cc5d84891c0eef625e6bc73f982de0a02b91d))
- Bump Microsoft.Extensions.Options and Microsoft.Extensions.Options.DataAnnotations (#356) ([ff8bb42](https://github.com/Feramance/Torrentarr/commit/ff8bb426bb6beb93ed54a39b41da5fc87328f23d))
- Bump Microsoft.EntityFrameworkCore.Sqlite from 10.0.9 to 10.0.10 (#350) ([1ab2e21](https://github.com/Feramance/Torrentarr/commit/1ab2e21b048407864594181d3384869ff3614a07))
- Bump Microsoft.Extensions.Hosting and Microsoft.Extensions.Logging.Abstractions (#353) ([5d4b938](https://github.com/Feramance/Torrentarr/commit/5d4b93881db3a28c64f447d51fd08f83c655897e))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 10.0.9 to 10.0.10 (#344) ([ff2a49e](https://github.com/Feramance/Torrentarr/commit/ff2a49ec2ff7f410de37531a501d93bdc108fff7))
- Bump Microsoft.Extensions.Configuration from 10.0.9 to 10.0.10 (#351) ([88b25af](https://github.com/Feramance/Torrentarr/commit/88b25afb8239fa744f4fb54bb869df9aa52e8574))
- Bump Microsoft.EntityFrameworkCore.InMemory from 10.0.9 to 10.0.10 (#349) ([3ca2ff8](https://github.com/Feramance/Torrentarr/commit/3ca2ff87206477d3d512327b74cc8cb043ec0cb8))
- Bump Microsoft.EntityFrameworkCore.Design from 10.0.9 to 10.0.10 (#348) ([cdc732f](https://github.com/Feramance/Torrentarr/commit/cdc732f361a6ff4d76a93d03a5a107560d5f1b9c))
- Bump Microsoft.EntityFrameworkCore from 10.0.9 to 10.0.10 (#347) ([3cc680f](https://github.com/Feramance/Torrentarr/commit/3cc680f9c5bee92c7fb44405e8ca6a99e9238f04))
- Bump Microsoft.AspNetCore.SpaServices.Extensions from 10.0.9 to 10.0.10 (#346) ([d8d3d18](https://github.com/Feramance/Torrentarr/commit/d8d3d18471824d6cc7c44ce4bf2e1a7e37fa127f))
- Bump Microsoft.AspNetCore.Authentication.OpenIdConnect from 10.0.9 to 10.0.10 (#343) ([16c5adb](https://github.com/Feramance/Torrentarr/commit/16c5adba176ec76097141c735aa4c2ac0595e4f7))
- Bump FluentAssertions from 8.9.0 to 8.10.0 (#342) ([f231c0b](https://github.com/Feramance/Torrentarr/commit/f231c0bb2770b25534054b70edc95a210835daa5))
- [pre-commit] auto fixes from pre-commit hooks ([b2ea5cb](https://github.com/Feramance/Torrentarr/commit/b2ea5cbc4893af8bd35a7182ac5b526235f86459))
- Update star history chart in README ([b1c320e](https://github.com/Feramance/Torrentarr/commit/b1c320e5c263f6e3bb8e9c82b690e9b411bb600f))
- Bump Tomlyn from 2.9.0 to 2.10.1 (#329) ([16f8705](https://github.com/Feramance/Torrentarr/commit/16f8705dfd4381f5bf894aa4de1c6dee1e8a23cf))
- Bump Serilog from 4.3.1 to 4.4.0 (#338) ([ab63ecd](https://github.com/Feramance/Torrentarr/commit/ab63ecd88800ac16f72d14ad992d1d7e7a73169b))
- build(deps-dev): Bump typescript-eslint from 8.62.0 to 8.63.0 in /webui (#337) ([8f61cb5](https://github.com/Feramance/Torrentarr/commit/8f61cb562164928474d73785919e4f4f07ab0605))

---

## v6.12.4 (2026-07-08)

### Bug Fixes
- [patch] Version bump ([4487e38](https://github.com/Feramance/Torrentarr/commit/4487e38223a20ba0c09ed1636b3a6de95e97c066))
- Fix Dependabot vulnerability overrides (#320) ([770dc55](https://github.com/Feramance/Torrentarr/commit/770dc5526d3a4138065f17597ccdb736a77a6284))

### Maintenance
- Align parity with qBitrr latest main and fix import completion semantics. ([f49384b](https://github.com/Feramance/Torrentarr/commit/f49384b17a82a8349dfaeb1215bb3078b0abd1a8))
- build(deps-dev): Bump postcss from 8.5.15 to 8.5.16 in /webui (#327) ([e94fab5](https://github.com/Feramance/Torrentarr/commit/e94fab5a92d8b9337a283b433fda7c22f3994d0a))
- build(deps): Bump @mantine/dates from 9.4.0 to 9.4.1 in /webui (#326) ([743a190](https://github.com/Feramance/Torrentarr/commit/743a190d358890b9183a8cb8fcb2350cd448132b))
- build(deps): Bump @mantine/hooks from 9.4.0 to 9.4.1 in /webui (#324) ([31acb05](https://github.com/Feramance/Torrentarr/commit/31acb05db4b263b7a54fa05f79f884ec638b7bae))
- build(deps-dev): Bump vite from 8.1.0 to 8.1.3 in /webui (#328) ([24ad435](https://github.com/Feramance/Torrentarr/commit/24ad435fdc00306841a30a3a71f60cc1a40d444e))
- build(deps): Bump @mantine/core from 9.4.0 to 9.4.1 in /webui (#325) ([14f83eb](https://github.com/Feramance/Torrentarr/commit/14f83ebb4be9ee4b91b7f9d2b4ee1ce184036b6d))
- build(deps-dev): Bump @types/node from 26.0.1 to 26.1.0 in /webui (#323) ([b4cdb39](https://github.com/Feramance/Torrentarr/commit/b4cdb398423db67c2ebadf8f78428350935114a2))
- build(deps-dev): Bump tailwindcss from 4.3.1 to 4.3.2 in /webui (#321) ([f97d5b6](https://github.com/Feramance/Torrentarr/commit/f97d5b69e3d598369e0b63bc988f5c7ada4f2c08))

---

## v6.12.3 (2026-06-30)

### Bug Fixes
- [patch] fix(webui): resolve frontend lint and build failures (#319) ([f1a4901](https://github.com/Feramance/Torrentarr/commit/f1a49012bc36164561d626368ce2b0cf4fa16ed3))
- fix: preserve CHANGE_ME qBit placeholder sections on config save (#282) ([269fb98](https://github.com/Feramance/Torrentarr/commit/269fb988130b4f1b735a98d2062ec4aa27536c4c))
- fix: gate CF-unmet torrent deletion on HnrAllowsDeleteAsync (#278) ([908ec29](https://github.com/Feramance/Torrentarr/commit/908ec29299b0b118807de8ce9738ebf5ed4a7ed7))
- fix: v5 import readiness and tagless worker DB scoping (#231) ([4098f75](https://github.com/Feramance/Torrentarr/commit/4098f75e0b0ac042f0316832504bfa31e9d51cd4))
- fix: block config password bypass, api config wipe, and sync/tagless bugs (#258) ([75c2896](https://github.com/Feramance/Torrentarr/commit/75c289600b735ec860ab72dc3022e39b985e7b71))

### Documentation
- docs: add PR validation report for 9 open pull requests (#302) ([a88f5d2](https://github.com/Feramance/Torrentarr/commit/a88f5d2922130351cf730ca8089b59da12663304))
- docs: Cursor Automation spec for PR triage on open/push (#273) ([d1a1f03](https://github.com/Feramance/Torrentarr/commit/d1a1f03e79b7b12f7a2313893244db4a57d6a12f))
- docs: one-shot PR triage audit report for open pull requests (#272) ([8684eb0](https://github.com/Feramance/Torrentarr/commit/8684eb06126747309af7de7a22a9bca56a57e603))

### Maintenance
- fix(ci): Docker openapi copy and ConfigReloader test isolation (#318) ([3c2b2bf](https://github.com/Feramance/Torrentarr/commit/3c2b2bf86d8a99d18a2384969a228a8a740ea9a4))
- Bump Swashbuckle.AspNetCore from 7.2.0 to 10.2.3 (#315) ([ddf9669](https://github.com/Feramance/Torrentarr/commit/ddf96693dd6e2a49ada6b69e174637e99da08467))
- Bump Tomlyn from 0.17.0 to 2.9.0 (#316) ([23629ed](https://github.com/Feramance/Torrentarr/commit/23629ed2464dd0e744051a907543258b8b9c69e0))
- build(deps-dev): Bump @types/node from 25.9.3 to 26.0.1 in /webui (#309) ([61fdad3](https://github.com/Feramance/Torrentarr/commit/61fdad318fbca324222e88e13ee806a483ba31e4))
- Bump xunit.runner.visualstudio from 2.8.2 to 3.1.5 (#317) ([dc339e3](https://github.com/Feramance/Torrentarr/commit/dc339e3ce098d7b678102c42d2eaf596960c28fa))
- build(deps-dev): Bump typescript-eslint from 8.61.1 to 8.62.0 in /webui (#312) ([2590970](https://github.com/Feramance/Torrentarr/commit/25909706ff9846ceb066088fcf4f5dfa05c216d3))
- Bump Microsoft.NET.Test.Sdk from 18.4.0 to 18.7.0 (#314) ([1569cfa](https://github.com/Feramance/Torrentarr/commit/1569cfa9ffae61ee2f02ac5e8bb61ae603bb3e1a))
- build(deps-dev): Bump eslint from 10.5.0 to 10.6.0 in /webui (#311) ([27d21af](https://github.com/Feramance/Torrentarr/commit/27d21af5042a20e26344771ce88b68f9d9754921))
- Bump Microsoft.NET.Test.Sdk from 18.6.0 to 18.7.0 (#313) ([72939f2](https://github.com/Feramance/Torrentarr/commit/72939f25c5baebc364b39cfa7744430d19787614))
- build(deps): Bump @mantine/dates from 9.3.2 to 9.4.0 in /webui (#306) ([53aab21](https://github.com/Feramance/Torrentarr/commit/53aab21eca4bbecb542d66820b084a5dda631b4a))
- build(deps-dev): Bump autoprefixer from 10.5.0 to 10.5.2 in /webui (#310) ([4332927](https://github.com/Feramance/Torrentarr/commit/4332927154d08fe31a5ee4017f35f818975ca0e7))
- build(deps-dev): Bump vite from 8.0.16 to 8.1.0 in /webui (#308) ([7bfb033](https://github.com/Feramance/Torrentarr/commit/7bfb033f86d6ced9753285464c701a065214e038))
- build(deps): Bump @mantine/hooks from 9.3.2 to 9.4.0 in /webui (#307) ([5193602](https://github.com/Feramance/Torrentarr/commit/5193602cf6880e43f7ca87bb3186fd9ba9448ee6))
- build(deps): Bump @mantine/core from 9.3.2 to 9.4.0 in /webui (#305) ([366316e](https://github.com/Feramance/Torrentarr/commit/366316e88fa799922c827a743aaab2bd39097a50))
- build(deps): Bump actions/setup-dotnet from 5.3.0 to 5.4.0 (#304) ([2e966e7](https://github.com/Feramance/Torrentarr/commit/2e966e79a03f52a1c476909153453d2866a650ac))
- Delete .cursor directory ([8a0afc8](https://github.com/Feramance/Torrentarr/commit/8a0afc8afcd2ee64e2364225b369dd8095bfc708))
- fix(multi-qbit): scope IsReadyForImportAsync client lookup by instance (#303) ([8097c8a](https://github.com/Feramance/Torrentarr/commit/8097c8a2177d3b5408881d66ba6fbd0998e9ea0e))
- Close qBitrr parity gaps: category workers, MatchSubcategories, retries (#280) ([8578a8f](https://github.com/Feramance/Torrentarr/commit/8578a8fb35a4a656afe58afbc626f3c9b38d71c5))
- Bump Serilog.Sinks.File from 6.0.0 to 7.0.0 (#300) ([a3a6087](https://github.com/Feramance/Torrentarr/commit/a3a6087b8a383717ff933085c0725990cd667ca6))
- build(deps): bump actions/checkout from 6 to 7 (#285) ([d0b010e](https://github.com/Feramance/Torrentarr/commit/d0b010e1427e95815cf951b769406bfd7783b47e))
- build(deps): bump react-hook-form from 7.79.0 to 7.80.0 in /webui (#292) ([9094d6d](https://github.com/Feramance/Torrentarr/commit/9094d6d666e2afcd051580bd620c247e73f3d16e))
- Bump Microsoft.Extensions.Options and Microsoft.Extensions.Options.DataAnnotations (#296) ([83e2393](https://github.com/Feramance/Torrentarr/commit/83e239333e4dc3a42e1d76d9d844e11871df1505))
- fix(multi-qbit): scope Imported checks by qBit instance (#281) ([8ef62f7](https://github.com/Feramance/Torrentarr/commit/8ef62f7a90661f5396276334516ae1dcbc5b6b17))
- fix(security): block PasswordHash bypass via whole-WebUI section replace (#283) ([e3845a4](https://github.com/Feramance/Torrentarr/commit/e3845a4e915a519e35795db8c21789dab8e8f563))
- Bump Polly from 8.6.6 to 8.7.0 (#297) ([23679f3](https://github.com/Feramance/Torrentarr/commit/23679f311089390c176c1d6efb76940c7e6ce76d))
- Bump Serilog.Sinks.Console from 6.0.0 to 6.1.1 (#299) ([5f86469](https://github.com/Feramance/Torrentarr/commit/5f864691570ef57aedafd8a6850693fc38d4e467))
- Bump Xunit.SkippableFact from 1.4.13 to 1.5.61 (#301) ([a0f9a60](https://github.com/Feramance/Torrentarr/commit/a0f9a601ef385d628c5a937b7050a0302da5cd33))
- Bump Serilog from 4.3.0 to 4.3.1 (#298) ([d1e99f9](https://github.com/Feramance/Torrentarr/commit/d1e99f9a4a13653d52e8f94ae349ca0c13299c1e))
- build(deps): bump @mantine/dates from 9.3.1 to 9.3.2 in /webui (#288) ([8cab217](https://github.com/Feramance/Torrentarr/commit/8cab21774059151e6b5efe0971eb7815eaab8280))
- Bump Microsoft.Extensions.Http from 10.0.8 to 10.0.9 (#294) ([4c59d01](https://github.com/Feramance/Torrentarr/commit/4c59d0181a84f9d4e7d3c687afd3c0fd75eb4859))
- build(deps-dev): bump vitest from 4.1.8 to 4.1.9 in /webui (#291) ([6eb6682](https://github.com/Feramance/Torrentarr/commit/6eb6682a96659ae9362029dec50946e923168ce9))
- build(deps): bump @mantine/core from 9.1.1 to 9.3.2 in /webui (#290) ([140704c](https://github.com/Feramance/Torrentarr/commit/140704cae5efa9a8243ae3345ba2df879ce2e695))
- build(deps-dev): bump eslint-plugin-react-refresh in /webui (#289) ([bf8ff38](https://github.com/Feramance/Torrentarr/commit/bf8ff383f3039be47e162e0d508ad8577b0b698f))
- build(deps-dev): bump typescript-eslint from 8.61.0 to 8.61.1 in /webui (#287) ([066f4fa](https://github.com/Feramance/Torrentarr/commit/066f4fae4c3a5c19504d23fa1746edac64045c50))
- build(deps): bump @mantine/hooks from 9.3.1 to 9.3.2 in /webui (#286) ([34c8e02](https://github.com/Feramance/Torrentarr/commit/34c8e02170385f790fa1eacda2b4c35ca543d63c))
- build(deps-dev): bump undici (#284) ([e045e4b](https://github.com/Feramance/Torrentarr/commit/e045e4b4593622c75e558cefea466a7a2dec694c))
- Delete docs/audits directory ([3f2c16f](https://github.com/Feramance/Torrentarr/commit/3f2c16ff9269c3e3c8d0b35d816df73041c87e63))
- build(deps): bump react-hook-form from 7.76.1 to 7.79.0 in /webui (#239) ([d80525f](https://github.com/Feramance/Torrentarr/commit/d80525fa7497651e791a34fda7ae462e80a060d7))
- build(deps-dev): bump @tailwindcss/postcss from 4.3.0 to 4.3.1 in /webui (#238) ([db93ab1](https://github.com/Feramance/Torrentarr/commit/db93ab150b91e7e9e68b180260baa88c24496031))
- build(deps-dev): Bump @vitest/coverage-v8 from 4.1.8 to 4.1.9 in /webui (#234) ([75a91e0](https://github.com/Feramance/Torrentarr/commit/75a91e045518c0226835028f42d0504468a5aedb))
- fix(sync): guard Lidarr track wipe when albums API is empty (#243) ([1c4c60e](https://github.com/Feramance/Torrentarr/commit/1c4c60e3ffd908c30918aeede31e0dd4e6bc8a87))
- fix(security): block PasswordHash changes via config API (#271) ([c3a63f2](https://github.com/Feramance/Torrentarr/commit/c3a63f278e63aea92802da17f75cb3a55985ad8c))

---

## v6.12.2 (2026-06-08)

### Features
- qBitrr 5.12.3 feature parity: TorrentPolicyManager (tracker sort + free-space gating), UrlBase subpath support, catalog rollups, Lidarr artists/thumbnails, category path validation, auth bootstrap setup token, OpenAPI expansion with CI drift check
- Comprehensive test coverage for parity surfaces (692 .NET + 148 Vitest non-live tests)

### Bug Fixes
- HnR dead-tracker: remove bare `"not found"` keyword from `SeedingService` (#412)
- WebUI `configForDI` compile error; config/env alias precedence and migration fixes

### Documentation
- Parity docs under `docs/parity/` with GitHub blob links for MkDocs CI
- Align `AGENTS.md`, `CLAUDE.md`, and config docs with `ExpectedConfigVersion = 6.12.2`

## v6.1.0 (2026-03-13)

### Features
- feat(docs): add Swagger UI in running app and MkDocs - Enable Swagger in all environments (Host + WebUI) - Add Bearer token support in Swagger UI for /api/* endpoints - Document /swagger in docs/webui/api.md - Add mkdocs-swagger-ui-tag, docs/webui/swagger.md, docs/assets/openapi.json - Add ExportOpenApiSpecTests to regenerate spec when TORRENTARR_EXPORT_OPENAPI=1 - Document spec regeneration in release-process and contributing - ensure-global-json: use latestMinor so 10.0.200 SDK is accepted by pre-commit - Also includes: WebUI auth helpers, login/set-password rate limiters, and related tests/docs. ([8c9a261](https://github.com/Feramance/Torrentarr/commit/8c9a2612675f1d0b829c7e4c1f24759c3b4036e5))

### Bug Fixes
- Fix main branch nightly docker and hook order ([1f8494f](https://github.com/Feramance/Torrentarr/commit/1f8494f238481c954c09d2f916212ae2f1465046))
- fix: add System.Collections.Concurrent for ConcurrentDictionary in rate limiters ([dcee0d2](https://github.com/Feramance/Torrentarr/commit/dcee0d265d31322ce337d3a98f8f44035f9ffeab))
- fix: add OpenIdConnect package to WebUI project for PR build ([683b791](https://github.com/Feramance/Torrentarr/commit/683b791d9043099d47f82a8f48eca3968dd56e70))

### Documentation
- docs: add WebUI auth docs and fix MkDocs git-revision plugin warnings ([b32116b](https://github.com/Feramance/Torrentarr/commit/b32116b948784bd314c43058f644dfd5a1e17b54))

### Maintenance
- fix(webui): modals close only on Close/Done/Cancel/Confirm (qBitrr #332) ([950190c](https://github.com/Feramance/Torrentarr/commit/950190c242638113d95a0c04e2fc00a80b802359))
- fix(tests): RadarrView timeout + security pass on auth paths ([657df2c](https://github.com/Feramance/Torrentarr/commit/657df2cf6c5133fdea5f3202faaf6cff096c36ba))
- test: use AllowAutoRedirect=false for logout test to assert on 302 ([eec2154](https://github.com/Feramance/Torrentarr/commit/eec2154a3effa209e721ad990e59a0bb7b74022a))
- ci: add .NET and Node setup to pre-commit workflow for local hooks ([88efe9a](https://github.com/Feramance/Torrentarr/commit/88efe9a71088cadf208170007f31736ba1555aea))
- fix(tests): use API token for Swagger spec test so it passes when auth enabled ([3df9a0c](https://github.com/Feramance/Torrentarr/commit/3df9a0cab7d299c2c97ddc0b322948d99b81f1dc))
- ci: harden build workflow and add pre-commit compile checks ([d825b10](https://github.com/Feramance/Torrentarr/commit/d825b100eeab93108fd82c71de01e130b7d83c97))
- pre-commit fixes ([46fffe7](https://github.com/Feramance/Torrentarr/commit/46fffe77db3c2cba0f2f83c50cf44fec3b1b6887))
- Align config version fallbacks with expected schema ([b6e55d8](https://github.com/Feramance/Torrentarr/commit/b6e55d86952475b29206a5c5f2ea7a35b07b200b))
- Gate PR Docker publish on build job ([30179e0](https://github.com/Feramance/Torrentarr/commit/30179e04d202b0b873fa069644d8dac8f4ae62cd))
- Auth by default for new installs with welcome setup screen ([ac2366b](https://github.com/Feramance/Torrentarr/commit/ac2366b2a4a73e5330d11054d49ea296dca3c366))
- Require build job before nightly Docker publish ([7415324](https://github.com/Feramance/Torrentarr/commit/7415324efdb5a4d60f02881bb5bec0c342575207))
- Consolidate CI: single build workflow, remove pull_requests and nightly ([851297e](https://github.com/Feramance/Torrentarr/commit/851297ebf64f90f24d91bac624f5d80434cab080))
- Make csproj selection deterministic in ensure-global-json ([73ec79a](https://github.com/Feramance/Torrentarr/commit/73ec79a19f5d894e2a5b09d56ceab126c5f4d212))
- fix(security): override immutable to 5.1.5 (CVE-2026-29063, GHSA-wf6x-7x77-mvgw) ([a785265](https://github.com/Feramance/Torrentarr/commit/a7852658d16706bd1985fe0c0bfa2bea577d4759))
- fix(deps): align Microsoft.Extensions and EF Core to 10.0.3 for Dependabot merge ([f0a8e1e](https://github.com/Feramance/Torrentarr/commit/f0a8e1ef98484df6eb0b2db46c9bf6422f39caea))
- Update config, services, WebUI and ConfigView ([dc3e1ae](https://github.com/Feramance/Torrentarr/commit/dc3e1aecbec41935497079aacab794f356057071))
- chore(deps): bump @mantine/hooks from 8.3.15 to 8.3.16 in /webui (#38) ([e65f5ff](https://github.com/Feramance/Torrentarr/commit/e65f5fff4875fa31cdace962186220487b85de84))
- chore(deps-dev): bump eslint from 10.0.1 to 10.0.3 in /webui (#31) ([644db82](https://github.com/Feramance/Torrentarr/commit/644db825315fbd31212e6b14e30076daeced9344))
- chore(deps-dev): bump typescript-eslint from 8.56.0 to 8.56.1 in /webui (#37) ([486c793](https://github.com/Feramance/Torrentarr/commit/486c793b490a618a580d460021df971c1d0429ab))
- chore(deps-dev): bump @types/node from 25.3.0 to 25.3.5 in /webui (#36) ([0d544cb](https://github.com/Feramance/Torrentarr/commit/0d544cbb59a11be50e08f164859d376bf4967f2c))
- chore(deps): bump @mantine/core from 8.3.15 to 8.3.16 in /webui (#34) ([934391e](https://github.com/Feramance/Torrentarr/commit/934391e3e073fb25965194a051caec369c151a4b))
- fix(config): fix DurationInput empty-string clamping bug ([74f0a06](https://github.com/Feramance/Torrentarr/commit/74f0a061a5d4ebf46e35de237d3922121f8919b7))
- Bump Microsoft.EntityFrameworkCore.InMemory from 9.0.0 to 10.0.3 ([b98250e](https://github.com/Feramance/Torrentarr/commit/b98250e8889e45f4b8a9a3b7f7ee0b7da137fbd5))
- Bump Microsoft.EntityFrameworkCore.Design from 9.0.0 to 10.0.3 ([f50535d](https://github.com/Feramance/Torrentarr/commit/f50535d72ff1bea4972e5efd56b4ab8e0022669c))
- Bump Microsoft.EntityFrameworkCore from 9.0.0 to 10.0.3 ([aa94c95](https://github.com/Feramance/Torrentarr/commit/aa94c954c351107f1737f0e4e24a1a322f0c0d1f))
- Bump Microsoft.AspNetCore.SpaServices.Extensions from 9.0.0 to 10.0.3 ([ffec7c6](https://github.com/Feramance/Torrentarr/commit/ffec7c6261d122524d805abfd670dee7c4765a88))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 9.0.0 to 10.0.3 ([59877b4](https://github.com/Feramance/Torrentarr/commit/59877b4ce32c8cfa576cf85a0d52dc480a6c89fb))
- chore(deps): bump docker/setup-buildx-action from 3 to 4 ([ca1f970](https://github.com/Feramance/Torrentarr/commit/ca1f970425c0d8ce38d958147b616eb0c78952ea))
- chore(deps): bump docker/login-action from 3 to 4 ([bd07038](https://github.com/Feramance/Torrentarr/commit/bd070382905734432b0d62465867c03bb42fe932))
- chore(deps): bump docker/metadata-action from 5 to 6 ([297f406](https://github.com/Feramance/Torrentarr/commit/297f40642a13fcd56359e15d533c1d9a8068ac64))
- chore(deps-dev): bump autoprefixer from 10.4.24 to 10.4.27 in /webui (#29) ([922ba82](https://github.com/Feramance/Torrentarr/commit/922ba82fc64a4a9ff6d94af8c989d96214e2a5f1))
- chore(deps): bump actions/setup-dotnet from 5.1.0 to 5.2.0 ([8f602b7](https://github.com/Feramance/Torrentarr/commit/8f602b77c1530654d272898a2387fc6552e20f62))
- chore(deps): bump docker/build-push-action from 6 to 7 ([adaa153](https://github.com/Feramance/Torrentarr/commit/adaa1539d4036c8eed2441f8fc53c85845db2d8d))
- fix(config): fix config view data flow and add missing fields ([ca9b4da](https://github.com/Feramance/Torrentarr/commit/ca9b4daf6c89fdb2954262e260309b942bc86fbc))
- chore: update .gitignore and CLAUDE.md ([60d1041](https://github.com/Feramance/Torrentarr/commit/60d1041e37bfd19f8bc37fd6a09b016f60da20e9))
- Docs and Processes UI: formatting and content updates, process state and tests ([9e52a03](https://github.com/Feramance/Torrentarr/commit/9e52a033bea0b8e1625a54253220f693f60d83b7))
- Update Patreon funding name to 'Feramance' ([c97d400](https://github.com/Feramance/Torrentarr/commit/c97d4004ab1c3d76486461ac891c5b49e4c70791))
- fix(auth): TokenOnly mode must set AuthDisabled=false not true ([a8d409f](https://github.com/Feramance/Torrentarr/commit/a8d409f148600a475cecc7a6fe0395a19c624719))
- security(auth): harden login, set-password, and config endpoints ([db9814a](https://github.com/Feramance/Torrentarr/commit/db9814a09c0a1ee09fc6cd79e12a8e0dc6294fb1))
- feat(auth): comprehensive auth test coverage + improved auth settings modal ([fafb065](https://github.com/Feramance/Torrentarr/commit/fafb0657975256a0674a3107135043745a5efab8))
- Cursor review: OIDC challenge check Authority/ClientId; AuthGate fetch and store token when auth disabled ([7e628f2](https://github.com/Feramance/Torrentarr/commit/7e628f281457ca6db03ae090375f2a33b6a67f9b))
- Cursor review: login constant-time bcrypt to prevent username enum; WebUI OIDC registration and challenge endpoint ([9eebf46](https://github.com/Feramance/Torrentarr/commit/9eebf46ff963531dc979dbaaf440bc83a86532b0))
- Cursor review: set-password revert config on save failure; AuthGate store token on initial getToken success ([96902dc](https://github.com/Feramance/Torrentarr/commit/96902dc0c066d015ecc52eb9331ea565b8cba585))
- fix(webui): add Name claim to Bearer identity for consistency with Host ([4f440bd](https://github.com/Feramance/Torrentarr/commit/4f440bd5b54abcf532338e72cb0a63bdb5fee89b))
- Cursor bot: constant-time token compare via SHA-256, restrict OIDC public path to challenge ([3646f22](https://github.com/Feramance/Torrentarr/commit/3646f22a78bda65c568a306500f5bd62c464468f))

---

## v6.0.0 (2026-03-03)

### Features
- [major] First initial release of Torrentarr ([cad60cd](https://github.com/Feramance/Torrentarr/commit/cad60cd977975b99dedadb86123df5fd908d4f55))
- Add Docker Hub pulls badge to README and docs ([df9ac31](https://github.com/Feramance/Torrentarr/commit/df9ac312a380534670cf34d03dac84e5c20e386f))
- Add pre-commit auto-fix workflow; update dockerhub-description, docs workflow, environment docs ([fe96ea3](https://github.com/Feramance/Torrentarr/commit/fe96ea33df40490f2cdfac463191ba4647163468))
- feat: complete qBitrr parity — all gaps implemented, tests, and docs updated ([f54c7cb](https://github.com/Feramance/Torrentarr/commit/f54c7cb1b0a7a1abc589c4c94c1eb9c30de83093))

### Bug Fixes
- fix: Lidarr empty state and Host API test parallelization ([dd67652](https://github.com/Feramance/Torrentarr/commit/dd676523246396bf941751f300379d2a2cc702aa))
- Fix ESLint: hook deps, Fast Refresh, TanStack Table incompatible-library ([04b6d9a](https://github.com/Feramance/Torrentarr/commit/04b6d9a167e8e388b1e9f41e84a68f39f9983305))
- fix: 10 bugs found in deep codebase review ([04250aa](https://github.com/Feramance/Torrentarr/commit/04250aa9c39086206378caf12c033cd5eb6351f2))
- fix: address 10 bugs found in deep codebase review ([ab4b510](https://github.com/Feramance/Torrentarr/commit/ab4b5105d473cd1a5a551ffa8506e0c3e1b2d5c9))
- fix: remove CS8620 warnings and add missing frontend API client functions ([d619864](https://github.com/Feramance/Torrentarr/commit/d6198640dd517f1537c488fa1b290ef6abbdbeb5))
- fix: implement tagless free space inline and remove dead IFreeSpaceService ([4e2133c](https://github.com/Feramance/Torrentarr/commit/4e2133cceb9380b8cb2e4b1413370fe5d9e066a1))
- fix: wire restart endpoints, meta force-refresh, and CA2017 log warnings ([f0852b2](https://github.com/Feramance/Torrentarr/commit/f0852b267972b96e1ebbec19e09d3dbb3a92f48a))

### Documentation
- docs: add Git commit rule to not use --no-verify in AGENTS.md and CLAUDE.md ([a46fffd](https://github.com/Feramance/Torrentarr/commit/a46fffda6ef5b669d9730a83251097dbdaddca8b))
- docs: clarify DB is torrentarr.db not qbitrr.db (config/schema compatible) ([bac3e0f](https://github.com/Feramance/Torrentarr/commit/bac3e0f5fcea983d9d8668085bd83b10f80aa4d5))
- docs: fix broken config-editor link in configuration/webui.md ([8176c0d](https://github.com/Feramance/Torrentarr/commit/8176c0d45f9578dc687645297613918ba6dd1f56))
- docs: replace remaining Torrentarr.db with qbitrr.db ([0ec5d78](https://github.com/Feramance/Torrentarr/commit/0ec5d782e35401e592d299241cd40473ac607e9d))
- docs: complete Torrentarr vs qBitrr plan (remaining items) ([77f6939](https://github.com/Feramance/Torrentarr/commit/77f693968e9be4d0b39e6b70d0f0bd12bb12f699))
- docs: align documentation with Torrentarr (C#) vs qBitrr ([42b2566](https://github.com/Feramance/Torrentarr/commit/42b25666cc51eb21fa5d9c2f5d95b3d66df4b935))
- docs: fix MkDocs build errors and warnings for GitHub Pages ([0597580](https://github.com/Feramance/Torrentarr/commit/0597580d2b6cfdc7c54f77a302ed41ef26cd5054))

### Maintenance
- fix(workflow): retry git push in pre-commit-autofix on transient failures ([043780f](https://github.com/Feramance/Torrentarr/commit/043780f224e23f7db1cab15cbd17a32b5949390d))
- fix(workflow): fix YAML syntax in pre-commit-autofix commit message ([0e5e915](https://github.com/Feramance/Torrentarr/commit/0e5e915b1f1b383ff0a1d5c9ef36ab64a1beeb8a))
- ci: add Docker Hub push and README sync workflow ([c63f58f](https://github.com/Feramance/Torrentarr/commit/c63f58f84898e5c05355e1a12abcfcaf5c63c357))
- chore: use torrentarr.db as database filename everywhere ([929be37](https://github.com/Feramance/Torrentarr/commit/929be3779f9610767830c5333910720b1ae0d6f5))
- fix(webui): ConfigVersionWarning.currentVersion as string, installation_type union ([c491017](https://github.com/Feramance/Torrentarr/commit/c491017670ae3b51bfededb6e72a3cdba2c55cf7))
- ci: add MkDocs workflow for GitHub Pages (docs build and deploy) ([2504054](https://github.com/Feramance/Torrentarr/commit/2504054b17755eab19d66a6eefa41a6b0fb14626))
- chore: apply pre-commit (line endings, format, exclude mkdocs.yml and webui from check-yaml/pretty-json) ([206a73a](https://github.com/Feramance/Torrentarr/commit/206a73abba75d15efc4e300409d73cfe3bf52de7))
- chore: sync updates, ConfigView lint fix, pre-commit install, docker-compose ([c39c839](https://github.com/Feramance/Torrentarr/commit/c39c83972daf99b03530bbd9e915796634595da8))
- chore: stop tracking wwwroot; build output only ([f6cb7f3](https://github.com/Feramance/Torrentarr/commit/f6cb7f3fc7e6d9bd63c58b543d8293253f4a64a9))
- Move torrent handling summary to top of Arr/qBit config modals (match qBitrr position) ([38f3058](https://github.com/Feramance/Torrentarr/commit/38f305897e9cdeaac0aac0a8e6d7500c2eea1af3))
- WebUI parity with qBitrr: API tokens, duration input, torrent summary, ErrorBoundary, AlreadyUpToDateModal, branding, a11y ([318e7de](https://github.com/Feramance/Torrentarr/commit/318e7de92d293611855b991155946387c294b89d))
- ci: add nightly and pre-commit workflows, extend CodeQL and Dependabot ([54cbee3](https://github.com/Feramance/Torrentarr/commit/54cbee3196e4fcd01c1ddbcae6fa64053cad4608))
- Bump Microsoft.AspNetCore.Mvc.Testing from 9.0.0 to 10.0.3 ([37a07b9](https://github.com/Feramance/Torrentarr/commit/37a07b9e9e179240da7903d561698192a5af0b65))
- Bump coverlet.collector from 6.0.2 to 8.0.0 ([2304c37](https://github.com/Feramance/Torrentarr/commit/2304c3724488ce400c4d57a3b655ed42f13be543))
- chore(deps-dev): bump @vitest/coverage-v8 from 3.2.4 to 4.0.18 in /webui ([0157baa](https://github.com/Feramance/Torrentarr/commit/0157baa714e30c24a9e3e5b1a3017870cda07271))
- Bump Microsoft.Extensions.Configuration and Microsoft.Extensions.Configuration.Binder (#16) ([f8a0baf](https://github.com/Feramance/Torrentarr/commit/f8a0bafa810f0d5be11a409bad9a89618986d599))
- chore(deps-dev): bump jsdom from 26.1.0 to 28.1.0 in /webui (#3) ([c12656b](https://github.com/Feramance/Torrentarr/commit/c12656b11b2e80dcba1c08f75702290883527dfa))
- chore(deps): bump actions/upload-artifact from 4 to 7 ([e556d9d](https://github.com/Feramance/Torrentarr/commit/e556d9df8e41e8274658c318cdcaafc08d724438))
- Remove unessary files ([3e8fca7](https://github.com/Feramance/Torrentarr/commit/3e8fca722cefc22278e68586279cbdc4a6b3c505))
- fix(ci): use ConfigVersion 5.9.2 in Host test config so GET /web/config returns flat shape ([c8ea19d](https://github.com/Feramance/Torrentarr/commit/c8ea19d9c48051a565eb07a9464438748cafc710))
- qBitrr parity: implement remaining 12 gaps ([411823b](https://github.com/Feramance/Torrentarr/commit/411823bab2d1c961760d296dc28d3250d8f6d213))
- chore(deps-dev): bump globals from 17.3.0 to 17.4.0 in /webui (#21) ([4eb57ea](https://github.com/Feramance/Torrentarr/commit/4eb57ea087e9bd7bce436cfae960d0be200c686e))
- chore(deps-dev): bump eslint-plugin-react-refresh in /webui (#20) ([ec339bb](https://github.com/Feramance/Torrentarr/commit/ec339bbbe4f285f972e64e4fa1f0c8be5e111913))
- chore(deps): bump react-syntax-highlighter in /webui (#19) ([6b52ba2](https://github.com/Feramance/Torrentarr/commit/6b52ba2958e0ea4ff76af13e808717274a8119a4))
- chore(deps-dev): bump tailwindcss from 4.2.0 to 4.2.1 in /webui (#18) ([751b096](https://github.com/Feramance/Torrentarr/commit/751b096b1a2e7eb045c9f0b890e75f1ac8fd734d))
- test: add 24 tests for ArrSyncService, TorrentProcessor, and ArrView ([c8810e4](https://github.com/Feramance/Torrentarr/commit/c8810e41472fd300d9057039bb22305eac47063e))
- test: add 65 tests for Infrastructure services and frontend components ([71d3c35](https://github.com/Feramance/Torrentarr/commit/71d3c3597744435be37c6099ad02abf7625069a4))
- test: add remaining service and page view tests ([0fd8b4f](https://github.com/Feramance/Torrentarr/commit/0fd8b4f69d2e71b4cabfade62725ec0284c013ab))
- test: add 57 infrastructure tests for service logic and private methods ([ece418b](https://github.com/Feramance/Torrentarr/commit/ece418bbbea66dbad183ab2804f5e964d9bdd853))
- test: add 74 tests covering previously untested endpoints and helpers ([e039ec9](https://github.com/Feramance/Torrentarr/commit/e039ec9d28938bea6d0616f3008c1dc684391db2))
- Bump Microsoft.AspNetCore.Mvc.NewtonsoftJson from 9.0.0 to 10.0.3 ([c042ea1](https://github.com/Feramance/Torrentarr/commit/c042ea194e3b88b0105c4e50196c047035d22226))
- chore(deps): bump node from 22-alpine to 25-alpine ([d2d4c19](https://github.com/Feramance/Torrentarr/commit/d2d4c199d768713305fb7c993dfacd3303d34f13))

---

## v5.9.1 (2026-02-22)

### Features
- chore: Add project essentials for open source release ([c189dd6](https://github.com/Torrentarr/Torrentarr/commit/c189dd619ffa62d486bffcb841b69d8a03a4efbf))
- docs: Add comprehensive project summary ([7aad038](https://github.com/Torrentarr/Torrentarr/commit/7aad038bb90afec87b2b2b7d39a9c446c70c8cc3))
- feat: Add comprehensive Docker support with multi-stage builds ([5cde09b](https://github.com/Torrentarr/Torrentarr/commit/5cde09b4af54299617979c9dbf4287e854d942f7))
- feat: Add React frontend with dashboard and media management ([219acda](https://github.com/Torrentarr/Torrentarr/commit/219acdac8c3deb9411ca46aa76795c4523614c95))
- feat: Integrate services into Workers and add comprehensive WebUI API endpoints ([62cf74e](https://github.com/Torrentarr/Torrentarr/commit/62cf74e56608201561feff5af352df05803188d9))
- feat: Add Arr media, seeding, and free space management services ([b248e42](https://github.com/Torrentarr/Torrentarr/commit/b248e420490672f95b9a2ec4648c6bacb10cd6e6))
- feat: Integrate torrent processing services into Workers ([4469512](https://github.com/Torrentarr/Torrentarr/commit/4469512d43692ebfd7b07efde05e3ac75fa0c952))
- Implement database models, API clients, orchestrator, and workers ([7353c23](https://github.com/Torrentarr/Torrentarr/commit/7353c23844c36bb95555e62ac9f88f9868877f4a))
- Add comprehensive README with setup instructions and project overview ([6b9db04](https://github.com/Torrentarr/Torrentarr/commit/6b9db046f447f902f4287355abc5dbe314bddd29))
- Implement core infrastructure: config, database, API clients, WebUI ([18c4c64](https://github.com/Torrentarr/Torrentarr/commit/18c4c64eb399f032ec29a2e7621875e2450bdcff))

### Bug Fixes
- [patch] test: trigger patch release v5.9.5 ([3608984](https://github.com/Torrentarr/Torrentarr/commit/36089848f449b0b2b647fc091985299ed316d6ef))
- [patch] test: trigger patch release v5.9.3 (attempt 3) ([4653c5f](https://github.com/Torrentarr/Torrentarr/commit/4653c5f7b7f5a1f0f1272083e07af8691f754eae))
- [patch] test: trigger patch release v5.9.3 ([8da047c](https://github.com/Torrentarr/Torrentarr/commit/8da047c09feb3f8260b7c3be5c67cb10802a38a6))
- [patch] test: trigger patch release to verify workflows ([1339ec4](https://github.com/Torrentarr/Torrentarr/commit/1339ec40d9e759530322a7e0267ea60d8ad1dc41))
- [patch] docs: update PLAN.md with release workflow notes ([4a9b4a1](https://github.com/Torrentarr/Torrentarr/commit/4a9b4a1e9af69a1db3f4b2485033830038619233))
- [patch] docs: update PLAN.md with docker build notes ([f3e9f6b](https://github.com/Torrentarr/Torrentarr/commit/f3e9f6b3353ce0bb28588c0338ea5802102f29ac))
- [patch] fix(ci): fix release workflow and CodeQL ([0489ac0](https://github.com/Torrentarr/Torrentarr/commit/0489ac0cc6577b1062a0d11a481eea7638a2996e))

### Documentation
- docs: Update README with current implementation status ([d530c0c](https://github.com/Torrentarr/Torrentarr/commit/d530c0c3559990edba52399c8eca88e3af438c59))

### Refactoring
- refactor: unify qBit instances and add comprehensive test suite ([94d5cba](https://github.com/Torrentarr/Torrentarr/commit/94d5cba2ea14599d38710236a279b2ebd819e911))

### Maintenance
- fix(ci): add stash/pull/pop before changelog commit ([e0abf30](https://github.com/Torrentarr/Torrentarr/commit/e0abf30d7d4f089e8ab3580332a6bd4269ea2c2e))
- fix(ci): remove redundant pull step in changelog job ([cff5e9a](https://github.com/Torrentarr/Torrentarr/commit/cff5e9a94bf51cd469ba9ee89447bc204ce46470))
- fix(ci): fix bump2version config and add version sync step ([c73fec9](https://github.com/Torrentarr/Torrentarr/commit/c73fec9769b00a7a00aac0b3f64a0db6739a588a))
- fix(docker): add npm timeout settings and cache mount for faster builds ([30b3a5b](https://github.com/Torrentarr/Torrentarr/commit/30b3a5bf677978c644327912b4384c4f46023bcb))
- fix(ci): add git pull rebase before changelog commit ([752b62d](https://github.com/Torrentarr/Torrentarr/commit/752b62d2ec317100c41502b5027ade24a24cd354))
- fix(ci): update all version fields in bump2version config ([2ad487b](https://github.com/Torrentarr/Torrentarr/commit/2ad487b04e52b635cf428771e9931f8803be63ad))
- fix(ci): escape braces in bump2version config ([e54a7d0](https://github.com/Torrentarr/Torrentarr/commit/e54a7d0ae5753066b1d8347958bfaa94275bc8bc))
- fix(ci): fix bump2version search pattern for TorrentarrConfig.cs ([e1e47f8](https://github.com/Torrentarr/Torrentarr/commit/e1e47f8225f3132b9ee67f9eb28c0689a150f7cb))
- fix(ci): fix workflow failures ([c37cfcc](https://github.com/Torrentarr/Torrentarr/commit/c37cfccc47eb3d15ae15bc44e31a3330e59b60c9))
- chore(deps-dev): bump @tailwindcss/postcss in /webui (#8) ([c55ec66](https://github.com/Torrentarr/Torrentarr/commit/c55ec6681b2f7d1d86ceccbc3cdebd50316f07ac))
- chore(deps-dev): bump tailwindcss from 4.1.18 to 4.2.0 in /webui (#6) ([8a71c60](https://github.com/Torrentarr/Torrentarr/commit/8a71c60ae40711ddb2dfc6824fcd6442426f0fb8))
- chore(deps): bump react-hook-form from 7.71.1 to 7.71.2 in /webui (#4) ([5949ade](https://github.com/Torrentarr/Torrentarr/commit/5949ade09336b6750f67cd6c8095e38386783f26))
- chore: add GitHub workflows, bump2version, issue templates, and fix logo ([d53bf97](https://github.com/Torrentarr/Torrentarr/commit/d53bf9737596edce71c0c6f916865c542629d3b9))
- refactor(seeding): move HnR to tracker-only config, add state-based removal logic ([8eb4ce5](https://github.com/Torrentarr/Torrentarr/commit/8eb4ce5008067eeb9b976a1c7220d383ce4a585e))
- chore: remove stale Commandarr.* files from pre-rename scaffold ([11dfaeb](https://github.com/Torrentarr/Torrentarr/commit/11dfaeb0606ea24521c733b1c8bf367ca099d98b))
- fix(docker): fix content root and config path in runtime container ([1dcbb8e](https://github.com/Torrentarr/Torrentarr/commit/1dcbb8eff574a35e5ace2f450cd19acd9d7d27fc))
- fix(docker): fix Dockerfile to build correctly with Vite frontend ([ebb3a4a](https://github.com/Torrentarr/Torrentarr/commit/ebb3a4a010fb62451772d727b049da097cb3164a))
- fix(webui/logs): security, reliability, and UX improvements ([28a7e07](https://github.com/Torrentarr/Torrentarr/commit/28a7e07aa37b530d27ba650b6ffb91a264fa9d9f))
- Initial project structure with .NET solution and NuGet packages ([7b54c13](https://github.com/Torrentarr/Torrentarr/commit/7b54c13e6faa976716ba3b45268538bf7e691e92))

---

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## v5.9.1

### Features

- C# port of qBitrr with same config.toml format and SQLite schema; database file is `torrentarr.db` (not `qbitrr.db`)
- Multi-qBittorrent instance support for load balancing and VPN isolation
- Process-isolated architecture - WebUI stays online even if workers crash
- Hit and Run protection with tracker-based seeding rules
- Per-torrent free space management with auto-pause/resume
- Missing media search and quality upgrade automation
- Media validation with ffprobe integration
- Real-time WebUI with React dashboard

### Technical

- Built on .NET 10 and ASP.NET Core
- Entity Framework Core with SQLite (WAL mode)
- RestSharp for API clients (qBittorrent, Radarr, Sonarr, Lidarr)
- Tomlyn for TOML configuration parsing
- Serilog for structured logging
- React 18 + TypeScript frontend with Vite
