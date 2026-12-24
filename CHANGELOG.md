# Changelog

## [0.26.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.25.1...v0.26.0) (2026-12-24)


### Features

* **sessions:** a transcript chunk may end in the middle of a line ([#343](https://github.com/voidprojectssoftware/protostar-registry/issues/343)) ([#346](https://github.com/voidprojectssoftware/protostar-registry/issues/346)) ([fab97c0](https://github.com/voidprojectssoftware/protostar-registry/commit/fab97c013dc757ae46d8ba93096ab5668ceb032e))


### Bug Fixes

* **telemetry:** log EF's database commands at Warning, not one line per query ([#344](https://github.com/voidprojectssoftware/protostar-registry/issues/344)) ([#345](https://github.com/voidprojectssoftware/protostar-registry/issues/345)) ([cfc1e97](https://github.com/voidprojectssoftware/protostar-registry/commit/cfc1e97522bf5cb2f9678bd0cb4ffdf65d1d9f5c))

## [0.25.1](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.25.0...v0.25.1) (2026-12-23)


### Bug Fixes

* **memory:** a change to a memory file saved over one stored meanwhile is refused and made again ([#341](https://github.com/voidprojectssoftware/protostar-registry/issues/341)) ([#342](https://github.com/voidprojectssoftware/protostar-registry/issues/342)) ([0ea356a](https://github.com/voidprojectssoftware/protostar-registry/commit/0ea356af4038339810ce9dcacbaae6d19796b74a))
* quiet the registry's three warnings from a hosted sync ([#335](https://github.com/voidprojectssoftware/protostar-registry/issues/335)) ([#339](https://github.com/voidprojectssoftware/protostar-registry/issues/339)) ([57b7825](https://github.com/voidprojectssoftware/protostar-registry/commit/57b7825f6a279751b792d063a10fffc3dc0484e2))
* **telemetry:** no token request's code_verifier in the logs ([#337](https://github.com/voidprojectssoftware/protostar-registry/issues/337)) ([#338](https://github.com/voidprojectssoftware/protostar-registry/issues/338)) ([3ead2ee](https://github.com/voidprojectssoftware/protostar-registry/commit/3ead2ee98a3eb773eaf49c66e3ceb8c7e58776e8))

## [0.25.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.24.2...v0.25.0) (2026-12-23)


### Features

* **identity:** an administrator closes an account and opens it again ([#315](https://github.com/voidprojectssoftware/protostar-registry/issues/315)) ([#334](https://github.com/voidprojectssoftware/protostar-registry/issues/334)) ([a859055](https://github.com/voidprojectssoftware/protostar-registry/commit/a8590554d2f215a474d820287495ae87d204edda))


### Bug Fixes

* a startup failure exits 70 with its exception logged, not 139 ([#330](https://github.com/voidprojectssoftware/protostar-registry/issues/330)) ([#333](https://github.com/voidprojectssoftware/protostar-registry/issues/333)) ([cd818dd](https://github.com/voidprojectssoftware/protostar-registry/commit/cd818dda4c3c4e56460e8f1cccada7420a95072e))

## [0.24.2](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.24.1...v0.24.2) (2026-12-23)


### Bug Fixes

* migrate --script applies: close AccountsWithoutGitHub's UPDATE with ';' ([#327](https://github.com/voidprojectssoftware/protostar-registry/issues/327)) ([#331](https://github.com/voidprojectssoftware/protostar-registry/issues/331)) ([16364bb](https://github.com/voidprojectssoftware/protostar-registry/commit/16364bbc351f062d5e1cd4df756f4c846f91d5a2))

## [0.24.1](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.24.0...v0.24.1) (2026-12-23)


### Bug Fixes

* copies of the registry that start together migrate once and all serve ([#326](https://github.com/voidprojectssoftware/protostar-registry/issues/326)) ([8060db8](https://github.com/voidprojectssoftware/protostar-registry/commit/8060db83c60ec617aba945d35b6370c893ff0e3e)), closes [#317](https://github.com/voidprojectssoftware/protostar-registry/issues/317)
* **projects:** store no git remote's user part with a session ([#312](https://github.com/voidprojectssoftware/protostar-registry/issues/312)) ([#325](https://github.com/voidprojectssoftware/protostar-registry/issues/325)) ([7324733](https://github.com/voidprojectssoftware/protostar-registry/commit/73247334e3dd5119f5097d8c65e3d0bef662c0ca))

## [0.24.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.23.0...v0.24.0) (2026-12-22)


### Features

* **apphost:** serve the documentation site with this checkout's docs live ([#307](https://github.com/voidprojectssoftware/protostar-registry/issues/307)) ([c6951ea](https://github.com/voidprojectssoftware/protostar-registry/commit/c6951eaa9523c5a31f0c1f12cc555ec3f66ca697))
* **identity:** an administrator's API for the CLI, behind a registry:admin scope ([#322](https://github.com/voidprojectssoftware/protostar-registry/issues/322)) ([#323](https://github.com/voidprojectssoftware/protostar-registry/issues/323)) ([0d7a674](https://github.com/voidprojectssoftware/protostar-registry/commit/0d7a6749dc9fcd011d5eaf298ebb4641e6093574))
* **identity:** the first account on a registry becomes its administrator ([#321](https://github.com/voidprojectssoftware/protostar-registry/issues/321)) ([#324](https://github.com/voidprojectssoftware/protostar-registry/issues/324)) ([4abd205](https://github.com/voidprojectssoftware/protostar-registry/commit/4abd205f8e3626871b47354dc9763ba4bb6190ea))

## [0.23.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.22.0...v0.23.0) (2026-12-22)


### Features

* **auth:** a password the registry makes, where passkeys cannot work ([#298](https://github.com/voidprojectssoftware/protostar-registry/issues/298)) ([#306](https://github.com/voidprojectssoftware/protostar-registry/issues/306)) ([56901ae](https://github.com/voidprojectssoftware/protostar-registry/commit/56901ae14f415158f02a2f13f796b04240c0f806))

## [0.22.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.21.0...v0.22.0) (2026-12-22)


### Features

* **auth:** no proof, no database connection, with SignIn__Key ([#286](https://github.com/voidprojectssoftware/protostar-registry/issues/286)) ([#302](https://github.com/voidprojectssoftware/protostar-registry/issues/302)) ([2194193](https://github.com/voidprojectssoftware/protostar-registry/commit/219419371a488d586dba1fb2786b05e0f2f87df1))

## [0.21.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.20.0...v0.21.0) (2026-12-21)


### Features

* **auth:** join and sign in with a passkey ([#284](https://github.com/voidprojectssoftware/protostar-registry/issues/284)) ([#299](https://github.com/voidprojectssoftware/protostar-registry/issues/299)) ([7bba83f](https://github.com/voidprojectssoftware/protostar-registry/commit/7bba83ff0a376e87141ead06a6d804cf0e8571ca))
* **auth:** recovery codes, the account page and create-recovery-link ([#285](https://github.com/voidprojectssoftware/protostar-registry/issues/285)) ([#301](https://github.com/voidprojectssoftware/protostar-registry/issues/301)) ([2999d28](https://github.com/voidprojectssoftware/protostar-registry/commit/2999d286bb67f66f3695a67a0e6a1f032a76d6de))

## [0.20.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.19.0...v0.20.0) (2026-12-21)


### Features

* **api:** a cold start opens no database connection until a request needs one ([#287](https://github.com/voidprojectssoftware/protostar-registry/issues/287)) ([#290](https://github.com/voidprojectssoftware/protostar-registry/issues/290)) ([c647468](https://github.com/voidprojectssoftware/protostar-registry/commit/c647468f8db0123008dede41318536fcbe572c31))
* **api:** operator commands export their telemetry before they end ([#288](https://github.com/voidprojectssoftware/protostar-registry/issues/288)) ([#295](https://github.com/voidprojectssoftware/protostar-registry/issues/295)) ([8b07006](https://github.com/voidprojectssoftware/protostar-registry/commit/8b07006601dc645e8d38d0ae306b0d9fd8917f86))
* **auth:** a sign-in key lets the registry refuse made-up cookies and tokens without its database ([#283](https://github.com/voidprojectssoftware/protostar-registry/issues/283)) ([#293](https://github.com/voidprojectssoftware/protostar-registry/issues/293)) ([a1d2f32](https://github.com/voidprojectssoftware/protostar-registry/commit/a1d2f32eaee26ed71a5e659b18d441e5a8696c66))
* **auth:** invites, the first account, and the commands create-invite and make-admin ([#282](https://github.com/voidprojectssoftware/protostar-registry/issues/282)) ([#296](https://github.com/voidprojectssoftware/protostar-registry/issues/296)) ([e88b8ab](https://github.com/voidprojectssoftware/protostar-registry/commit/e88b8abf5fd340ad1afec29833cccfa73ecb789f))
* **auth:** shared sign-in pages with a strict policy, and a page when a GitHub callback fails ([#281](https://github.com/voidprojectssoftware/protostar-registry/issues/281)) ([#292](https://github.com/voidprojectssoftware/protostar-registry/issues/292)) ([2a09bc1](https://github.com/voidprojectssoftware/protostar-registry/commit/2a09bc19d45b4a5df696d7189b79f28b7ecfcedd))
* **auth:** the registry's sign-in providers are a setting, and an account needs no GitHub id ([#280](https://github.com/voidprojectssoftware/protostar-registry/issues/280)) ([#289](https://github.com/voidprojectssoftware/protostar-registry/issues/289)) ([b6dd105](https://github.com/voidprojectssoftware/protostar-registry/commit/b6dd105c53ff6c95515f5a57205e172799509742))


### Bug Fixes

* **api:** a telemetry flush does nothing once its host has stopped ([#294](https://github.com/voidprojectssoftware/protostar-registry/issues/294)) ([#297](https://github.com/voidprojectssoftware/protostar-registry/issues/297)) ([773d531](https://github.com/voidprojectssoftware/protostar-registry/commit/773d5317344979646ae7b304467e2694db80b252))

## [0.19.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.18.0...v0.19.0) (2026-12-20)


### Features

* **api:** the registry refuses a bucket that does not belong to its database ([#274](https://github.com/voidprojectssoftware/protostar-registry/issues/274)) ([#278](https://github.com/voidprojectssoftware/protostar-registry/issues/278)) ([28588b0](https://github.com/voidprojectssoftware/protostar-registry/commit/28588b09eeed20b78298ac695705a71b15d2eb47))


### Bug Fixes

* **api:** an old instance stops sweeping and compacting once a newer registry migrates its database ([#273](https://github.com/voidprojectssoftware/protostar-registry/issues/273)) ([#276](https://github.com/voidprojectssoftware/protostar-registry/issues/276)) ([d6fb617](https://github.com/voidprojectssoftware/protostar-registry/commit/d6fb6179b4a51d6ddaa5f1818659f167e6cfa519))
* **api:** sweep-orphan-blobs checks the schema, and a sweep never empties a store its database does not know ([#271](https://github.com/voidprojectssoftware/protostar-registry/issues/271)) ([#272](https://github.com/voidprojectssoftware/protostar-registry/issues/272)) ([d45ed3f](https://github.com/voidprojectssoftware/protostar-registry/commit/d45ed3f23071e7d073bc1fffcaa9d0e28050a722))

## [0.18.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.17.0...v0.18.0) (2026-12-20)


### Features

* refuse requests that did not come through the front door ([#268](https://github.com/voidprojectssoftware/protostar-registry/issues/268)) ([#269](https://github.com/voidprojectssoftware/protostar-registry/issues/269)) ([98f9043](https://github.com/voidprojectssoftware/protostar-registry/commit/98f90430b1826e90931bff0eac3ac90b5b5d2cc0))

## [0.17.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.16.0...v0.17.0) (2026-12-16)


### Features

* **api:** one configured public origin for callbacks, issuer and MCP ([#251](https://github.com/voidprojectssoftware/protostar-registry/issues/251)) ([#257](https://github.com/voidprojectssoftware/protostar-registry/issues/257)) ([b70b6fa](https://github.com/voidprojectssoftware/protostar-registry/commit/b70b6faffb2d017e80eac90fcd16dd8284f970ac))
* **api:** upload limits are settings, served in /v1/meta and enforced per route ([#254](https://github.com/voidprojectssoftware/protostar-registry/issues/254)) ([#262](https://github.com/voidprojectssoftware/protostar-registry/issues/262)) ([f142bbc](https://github.com/voidprojectssoftware/protostar-registry/commit/f142bbc947e3e2277109ac463b2f1facb0cd9c0f))
* **identity:** Data Protection keys persist in Postgres, encrypted with the token encryption certificate ([#248](https://github.com/voidprojectssoftware/protostar-registry/issues/248)) ([#259](https://github.com/voidprojectssoftware/protostar-registry/issues/259)) ([8b237d5](https://github.com/voidprojectssoftware/protostar-registry/commit/8b237d5de59bee8037fa828ab49b4564b1e3278c))
* **identity:** token certificates can be given as base64 in configuration ([#249](https://github.com/voidprojectssoftware/protostar-registry/issues/249)) ([#256](https://github.com/voidprojectssoftware/protostar-registry/issues/256)) ([c5d2cf2](https://github.com/voidprojectssoftware/protostar-registry/commit/c5d2cf25a14b9cc1b96764447354bb25ecd22659))
* **objectstore:** the s3 provider runs on an AWS role and a bucket it may not create ([#250](https://github.com/voidprojectssoftware/protostar-registry/issues/250)) ([#258](https://github.com/voidprojectssoftware/protostar-registry/issues/258)) ([5e60f06](https://github.com/voidprojectssoftware/protostar-registry/commit/5e60f06af4e232c3be4ca50c77edbc48f0924206))
* **telemetry:** flush the exporters at the end of each request when configured ([#253](https://github.com/voidprojectssoftware/protostar-registry/issues/253)) ([#263](https://github.com/voidprojectssoftware/protostar-registry/issues/263)) ([2aff095](https://github.com/voidprojectssoftware/protostar-registry/commit/2aff0956a05dcfa414edc092100e87100e4d4d62))
* **telemetry:** the relay can forward inline, within the request ([#252](https://github.com/voidprojectssoftware/protostar-registry/issues/252)) ([#260](https://github.com/voidprojectssoftware/protostar-registry/issues/260)) ([14964e2](https://github.com/voidprojectssoftware/protostar-registry/commit/14964e2db881cf66e75b1c8b5b547460cfa62639))

## [0.16.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.15.0...v0.16.0) (2026-12-16)


### Features

* **telemetry:** relay a signed-in CLI's OTLP to the registry's collector ([#175](https://github.com/voidprojectssoftware/protostar-registry/issues/175)) ([#243](https://github.com/voidprojectssoftware/protostar-registry/issues/243)) ([d277414](https://github.com/voidprojectssoftware/protostar-registry/commit/d2774145dff19b6741ca50a5beb0b46299e460a4))


### Bug Fixes

* **objectstore:** a filesystem put retries when a racing delete removes the folder its mkdir found ([#242](https://github.com/voidprojectssoftware/protostar-registry/issues/242)) ([#245](https://github.com/voidprojectssoftware/protostar-registry/issues/245)) ([acf846b](https://github.com/voidprojectssoftware/protostar-registry/commit/acf846b1df6cb31b2bed51c31f58c228cbd31707))

## [0.15.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.14.0...v0.15.0) (2026-12-16)


### Features

* **mcp:** list_memory and get_memory say when memory was written (protostar-cli[#373](https://github.com/voidprojectssoftware/protostar-registry/issues/373)) ([#240](https://github.com/voidprojectssoftware/protostar-registry/issues/240)) ([280fd61](https://github.com/voidprojectssoftware/protostar-registry/commit/280fd619d8bd6b3898398753f3a58240fb014331))
* **memory:** versions carry when they were written on the machine ([#227](https://github.com/voidprojectssoftware/protostar-registry/issues/227)) ([#239](https://github.com/voidprojectssoftware/protostar-registry/issues/239)) ([3dc0e1c](https://github.com/voidprojectssoftware/protostar-registry/commit/3dc0e1c045e20964f0dbcbef196654d7225383f6))


### Bug Fixes

* **history:** an old name of a renamed then deleted item reads as that item's history ([#226](https://github.com/voidprojectssoftware/protostar-registry/issues/226)) ([#237](https://github.com/voidprojectssoftware/protostar-registry/issues/237)) ([021f142](https://github.com/voidprojectssoftware/protostar-registry/commit/021f1428686c2cb39469c94978907916861f8c68))

## [0.14.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.13.0...v0.14.0) (2026-12-16)


### Features

* **api:** blob storage is a provider, with a filesystem adapter beside S3 ([#202](https://github.com/voidprojectssoftware/protostar-registry/issues/202)) ([#205](https://github.com/voidprojectssoftware/protostar-registry/issues/205)) ([10c9590](https://github.com/voidprojectssoftware/protostar-registry/commit/10c95905dddae65a9d66e64787afd9c824bcfcec))
* **api:** filesystem object store refuses a folder that is not the one it wrote to ([#211](https://github.com/voidprojectssoftware/protostar-registry/issues/211)) ([#213](https://github.com/voidprojectssoftware/protostar-registry/issues/213)) ([8989662](https://github.com/voidprojectssoftware/protostar-registry/commit/89896629de87b8fa0c09b55117ef4b59d383ec8d))
* **api:** history is one entry per version, and several dev users in Development ([#215](https://github.com/voidprojectssoftware/protostar-registry/issues/215)) ([#219](https://github.com/voidprojectssoftware/protostar-registry/issues/219)) ([90400c0](https://github.com/voidprojectssoftware/protostar-registry/commit/90400c006323ec8160eba797d4f76384e14b33ba))
* **api:** registry answers for memory relations, project lookup, limits, memory template and cluster coverage ([#133](https://github.com/voidprojectssoftware/protostar-registry/issues/133)) ([#199](https://github.com/voidprojectssoftware/protostar-registry/issues/199)) ([7b5c516](https://github.com/voidprojectssoftware/protostar-registry/commit/7b5c516068bac88308fb528eba19e91d7b6540d7))
* **api:** serve the secret patterns at GET /v1/secret-patterns, capability secret-patterns (protostar-cli[#224](https://github.com/voidprojectssoftware/protostar-registry/issues/224)) ([#231](https://github.com/voidprojectssoftware/protostar-registry/issues/231)) ([d2781b2](https://github.com/voidprojectssoftware/protostar-registry/commit/d2781b2d83c5edb7a7be40d6b89afd1f3200fad5))
* **mcp:** a request to /mcp may name its machine in Protostar-Machine ([#206](https://github.com/voidprojectssoftware/protostar-registry/issues/206)) ([#228](https://github.com/voidprojectssoftware/protostar-registry/issues/228)) ([cbee3d6](https://github.com/voidprojectssoftware/protostar-registry/commit/cbee3d6ab22c777bec9d61bb3aac4723c4538049))
* **sessions:** a session that ends with nothing new to send says so on its own, and is compacted at once ([#221](https://github.com/voidprojectssoftware/protostar-registry/issues/221)) ([#222](https://github.com/voidprojectssoftware/protostar-registry/issues/222)) ([8d48cf8](https://github.com/voidprojectssoftware/protostar-registry/commit/8d48cf810773c20c4702e3f2434cfbbb431181ef))
* **sessions:** compact a transcript's small chunks into zstd blobs when its session ends or grows ([#201](https://github.com/voidprojectssoftware/protostar-registry/issues/201)) ([#210](https://github.com/voidprojectssoftware/protostar-registry/issues/210)) ([d76f4a9](https://github.com/voidprojectssoftware/protostar-registry/commit/d76f4a9740ca488d501aa2984e4a94a812146a84))
* **sessions:** store transcript chunks as zstd with a per-chunk encoding, accept zstd uploads, report stored bytes ([#201](https://github.com/voidprojectssoftware/protostar-registry/issues/201)) ([#209](https://github.com/voidprojectssoftware/protostar-registry/issues/209)) ([ed0b1ac](https://github.com/voidprojectssoftware/protostar-registry/commit/ed0b1ac75adebc41d2d5732e3a5aa50b4d27a9b9))


### Bug Fixes

* **api:** date memory search hits by version, keep rename label after delete ([#224](https://github.com/voidprojectssoftware/protostar-registry/issues/224)) ([#225](https://github.com/voidprojectssoftware/protostar-registry/issues/225)) ([317bc77](https://github.com/voidprojectssoftware/protostar-registry/commit/317bc7704363ceefabd4f915610e2a14bdda5f78))
* **api:** skill and agent lookup resolve project by the project-lookup rule, refusing shared or unknown project text ([#200](https://github.com/voidprojectssoftware/protostar-registry/issues/200)) ([#229](https://github.com/voidprojectssoftware/protostar-registry/issues/229)) ([dbe65c9](https://github.com/voidprojectssoftware/protostar-registry/commit/dbe65c9e662e4f12b79103612d79650bd8431f78))
* **machines:** a rename no longer marks a machine as seen ([#204](https://github.com/voidprojectssoftware/protostar-registry/issues/204)) ([#234](https://github.com/voidprojectssoftware/protostar-registry/issues/234)) ([2f64403](https://github.com/voidprojectssoftware/protostar-registry/commit/2f64403656eedca19b3a7d3d5d84a26cf440bee8))
* **machines:** the CLI's own /mcp sign-in is not listed while nothing was written as it ([#220](https://github.com/voidprojectssoftware/protostar-registry/issues/220)) ([#236](https://github.com/voidprojectssoftware/protostar-registry/issues/236)) ([5f37530](https://github.com/voidprojectssoftware/protostar-registry/commit/5f37530b9ea1c1c1e6532cb52937269c18e8dc32))
* **mcp:** diff_config names its change values as the diff answers them (protostar-cli[#216](https://github.com/voidprojectssoftware/protostar-registry/issues/216)) ([#230](https://github.com/voidprojectssoftware/protostar-registry/issues/230)) ([0c16138](https://github.com/voidprojectssoftware/protostar-registry/commit/0c161380af8c939344af76ac8318c5258d325acc))
* **objectstore:** filesystem put survives a racing delete of its folder ([#232](https://github.com/voidprojectssoftware/protostar-registry/issues/232)) ([#233](https://github.com/voidprojectssoftware/protostar-registry/issues/233)) ([cee5f7d](https://github.com/voidprojectssoftware/protostar-registry/commit/cee5f7d5eae436a5916625c67a26bd9488f04c9c))
* **search:** snippets keep &lt;placeholders&gt; verbatim, markers cannot collide with text ([#203](https://github.com/voidprojectssoftware/protostar-registry/issues/203)) ([#235](https://github.com/voidprojectssoftware/protostar-registry/issues/235)) ([feaec42](https://github.com/voidprojectssoftware/protostar-registry/commit/feaec42a7e5fde6dad3965956eb1eb85e96d2239))

## [0.13.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.12.0...v0.13.0) (2026-12-14)


### Features

* **api:** registry owns rename name lines, the name rule and create templates ([#181](https://github.com/voidprojectssoftware/protostar-registry/issues/181)) ([#197](https://github.com/voidprojectssoftware/protostar-registry/issues/197)) ([4e0a1e5](https://github.com/voidprojectssoftware/protostar-registry/commit/4e0a1e54ac5af73967d872aa8504bd574197b401))
* **api:** the last returned schemas carry the id of what they describe ([#187](https://github.com/voidprojectssoftware/protostar-registry/issues/187)) ([#194](https://github.com/voidprojectssoftware/protostar-registry/issues/194)) ([29d50a1](https://github.com/voidprojectssoftware/protostar-registry/commit/29d50a172dee670a78b5e7544390fcb5893e84c0))
* **api:** WSL and any drive's home folder read as ~, and a snapshot read says where its version came from ([#191](https://github.com/voidprojectssoftware/protostar-registry/issues/191)) ([#195](https://github.com/voidprojectssoftware/protostar-registry/issues/195)) ([af9b6c3](https://github.com/voidprojectssoftware/protostar-registry/commit/af9b6c32413f3f73b4baf5345afb2fd3d8f32215))


### Bug Fixes

* **telemetry:** library messages leave neither other libraries' log text nor their span exception events, and exporter noise drops to Warning ([#193](https://github.com/voidprojectssoftware/protostar-registry/issues/193)) ([#198](https://github.com/voidprojectssoftware/protostar-registry/issues/198)) ([5fec247](https://github.com/voidprojectssoftware/protostar-registry/commit/5fec24712af7270c4609fc96bb2d9e6ef4bc2d48))

## [0.12.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.11.0...v0.12.0) (2026-12-14)


### Features

* **api:** a cluster carries one named configuration (protostar-cli[#215](https://github.com/voidprojectssoftware/protostar-registry/issues/215)) ([#186](https://github.com/voidprojectssoftware/protostar-registry/issues/186)) ([ee25588](https://github.com/voidprojectssoftware/protostar-registry/commit/ee25588252d04e52dcf4164e20820a510fa4c747))
* **api:** every transcript and machine snapshot has its own id, and a guard keeps every returned resource carrying one ([#156](https://github.com/voidprojectssoftware/protostar-registry/issues/156)) ([#183](https://github.com/voidprojectssoftware/protostar-registry/issues/183)) ([edcfa6f](https://github.com/voidprojectssoftware/protostar-registry/commit/edcfa6f1d0ae3779856e352ef9207df093b72f44))
* **api:** every version records where it came from ([#164](https://github.com/voidprojectssoftware/protostar-registry/issues/164)) ([#190](https://github.com/voidprojectssoftware/protostar-registry/issues/190)) ([066948c](https://github.com/voidprojectssoftware/protostar-registry/commit/066948c8b2abf1ab97e4ac81d72fecc9697cc196))
* **api:** linking a folder to a project carries its memory, merging same-path files ([#160](https://github.com/voidprojectssoftware/protostar-registry/issues/160)) ([#169](https://github.com/voidprojectssoftware/protostar-registry/issues/169)) ([5f5b1c0](https://github.com/voidprojectssoftware/protostar-registry/commit/5f5b1c038a96ec59ebccfc8986ff7a5f6fe1dd93))
* **api:** list the versions of a skill or an agent ([#167](https://github.com/voidprojectssoftware/protostar-registry/issues/167)) ([#184](https://github.com/voidprojectssoftware/protostar-registry/issues/184)) ([342d6d1](https://github.com/voidprojectssoftware/protostar-registry/commit/342d6d1ec3f058dce94e70a2c1cb1f02f1034cce))
* **api:** move one memory file to another project by its id ([#161](https://github.com/voidprojectssoftware/protostar-registry/issues/161)) ([#177](https://github.com/voidprojectssoftware/protostar-registry/issues/177)) ([47c7e49](https://github.com/voidprojectssoftware/protostar-registry/commit/47c7e49897e5d230d7891717216ccef2e3d208f9))
* **api:** projects have a short name a person chooses, unique per owner ([#163](https://github.com/voidprojectssoftware/protostar-registry/issues/163)) ([#176](https://github.com/voidprojectssoftware/protostar-registry/issues/176)) ([20d49dd](https://github.com/voidprojectssoftware/protostar-registry/commit/20d49dd086fabd7718348d3e1d4fe1905943516a))
* **api:** the registry answers a skill or agent copy's sync state ([#132](https://github.com/voidprojectssoftware/protostar-registry/issues/132)) ([#180](https://github.com/voidprojectssoftware/protostar-registry/issues/180)) ([4b2ba79](https://github.com/voidprojectssoftware/protostar-registry/commit/4b2ba79f8f9b0537cad30be7c70538d95dd3be41))
* **telemetry:** a span in every service method endpoints and tools call, with protostar attributes and the architecture check ([#170](https://github.com/voidprojectssoftware/protostar-registry/issues/170)) ([#188](https://github.com/voidprojectssoftware/protostar-registry/issues/188)) ([eeb751a](https://github.com/voidprojectssoftware/protostar-registry/commit/eeb751ae61736cb84716acdc1cd7a9506bf9dd73))
* **telemetry:** object store spans through TracedBlobStore, and source-generated, content-free logs ([#171](https://github.com/voidprojectssoftware/protostar-registry/issues/171), [#172](https://github.com/voidprojectssoftware/protostar-registry/issues/172)) ([#189](https://github.com/voidprojectssoftware/protostar-registry/issues/189)) ([923b761](https://github.com/voidprojectssoftware/protostar-registry/commit/923b761d8be17409182dcdcb3c2dc6d9632f1b9b))

## [0.11.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.10.0...v0.11.0) (2026-12-14)


### Features

* **api:** cluster, project and machine tools over MCP ([#130](https://github.com/voidprojectssoftware/protostar-registry/issues/130)) ([#158](https://github.com/voidprojectssoftware/protostar-registry/issues/158)) ([25c3659](https://github.com/voidprojectssoftware/protostar-registry/commit/25c36596f8703c012d75d020707aa126fce1fb01))
* **api:** configuration tools over MCP, with one diff for both clients ([#131](https://github.com/voidprojectssoftware/protostar-registry/issues/131)) ([#178](https://github.com/voidprojectssoftware/protostar-registry/issues/178)) ([5a5f3ac](https://github.com/voidprojectssoftware/protostar-registry/commit/5a5f3ac0f1f6604356e3c1028962077a6f0152ea))
* **api:** delete previews and destructive MCP tools with confirm ([#134](https://github.com/voidprojectssoftware/protostar-registry/issues/134)) ([#165](https://github.com/voidprojectssoftware/protostar-registry/issues/165)) ([4a05dbc](https://github.com/voidprojectssoftware/protostar-registry/commit/4a05dbc908839653869adc30fc2cfaf2d083dcaf))
* **api:** every memory file has its own id, at /v1/memories/{id} ([#155](https://github.com/voidprojectssoftware/protostar-registry/issues/155)) ([#162](https://github.com/voidprojectssoftware/protostar-registry/issues/162)) ([e0b60fc](https://github.com/voidprojectssoftware/protostar-registry/commit/e0b60fc39a02d3ebcc4f862172858774f8de3be7))
* **api:** named configurations, versioned like agents, with a configuration as a diff side (protostar-cli[#214](https://github.com/voidprojectssoftware/protostar-registry/issues/214)) ([#166](https://github.com/voidprojectssoftware/protostar-registry/issues/166)) ([52a3aff](https://github.com/voidprojectssoftware/protostar-registry/commit/52a3aff9a9ed91c6f66e21a12bb54e8458dbf2d1))

## [0.10.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.9.0...v0.10.0) (2026-12-14)


### Features

* **api:** connect any MCP client with a consent page ([#135](https://github.com/voidprojectssoftware/protostar-registry/issues/135), [#151](https://github.com/voidprojectssoftware/protostar-registry/issues/151)) ([#153](https://github.com/voidprojectssoftware/protostar-registry/issues/153)) ([86e7277](https://github.com/voidprojectssoftware/protostar-registry/commit/86e7277eaf3a8b0acc5b44ced9a328be4357972b))
* **api:** MCP clients sign in to /mcp with the browser ([#128](https://github.com/voidprojectssoftware/protostar-registry/issues/128)) ([#150](https://github.com/voidprojectssoftware/protostar-registry/issues/150)) ([90503d0](https://github.com/voidprojectssoftware/protostar-registry/commit/90503d047a590de3131f0cbd60eda648c951e72a))

## [0.9.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.8.0...v0.9.0) (2026-12-14)


### Features

* **api:** agents reach the registry's own MCP endpoint at /mcp ([#127](https://github.com/voidprojectssoftware/protostar-registry/issues/127)) ([#144](https://github.com/voidprojectssoftware/protostar-registry/issues/144)) ([7b0178e](https://github.com/voidprojectssoftware/protostar-registry/commit/7b0178e60886cc8d0ca9178a82a802dcb5dfd6cd))
* **api:** choose whether the registry migrates on start, and run or print the migration on its own ([#141](https://github.com/voidprojectssoftware/protostar-registry/issues/141)) ([#145](https://github.com/voidprojectssoftware/protostar-registry/issues/145)) ([4c8fb4d](https://github.com/voidprojectssoftware/protostar-registry/commit/4c8fb4d03800b225b423490c11aca9ef4b48da5f))
* **api:** skills, agents and memory tools over MCP, writes included ([#129](https://github.com/voidprojectssoftware/protostar-registry/issues/129)) ([#147](https://github.com/voidprojectssoftware/protostar-registry/issues/147)) ([4a502e9](https://github.com/voidprojectssoftware/protostar-registry/commit/4a502e92160e30fd58b5ca8919df3da81caa49fd))
* **config:** one registry diff for configuration documents (protostar-cli[#27](https://github.com/voidprojectssoftware/protostar-registry/issues/27)) ([#146](https://github.com/voidprojectssoftware/protostar-registry/issues/146)) ([71e498e](https://github.com/voidprojectssoftware/protostar-registry/commit/71e498e02e70b2d6cab4ba637d4931238aa8ed1f))
* **configurations:** machine snapshots of a harness setup (protostar-cli[#26](https://github.com/voidprojectssoftware/protostar-registry/issues/26)) ([#136](https://github.com/voidprojectssoftware/protostar-registry/issues/136)) ([ef60746](https://github.com/voidprojectssoftware/protostar-registry/commit/ef60746c12b9d264239a821924ca5085edc1ba7a))
* **deploy:** update a self-hosted registry with one command, backed up first, with migrations CI proves ([#140](https://github.com/voidprojectssoftware/protostar-registry/issues/140)) ([#143](https://github.com/voidprojectssoftware/protostar-registry/issues/143)) ([a5513bf](https://github.com/voidprojectssoftware/protostar-registry/commit/a5513bf176bc2e2633e9c4db2ad1e31e37f42a8d))
* **memory:** memory nobody can place is backed up under a stand-in project (protostar-cli[#219](https://github.com/voidprojectssoftware/protostar-registry/issues/219)) ([#138](https://github.com/voidprojectssoftware/protostar-registry/issues/138)) ([36575c0](https://github.com/voidprojectssoftware/protostar-registry/commit/36575c0d585fb64468149e59f0051369bd11572c))

## [0.8.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.7.0...v0.8.0) (2026-12-14)


### Features

* **image:** publish the registry image for linux/arm64 as well as linux/amd64 ([#117](https://github.com/voidprojectssoftware/protostar-registry/issues/117)) ([#123](https://github.com/voidprojectssoftware/protostar-registry/issues/123)) ([a40b2fb](https://github.com/voidprojectssoftware/protostar-registry/commit/a40b2fb7e29d0ff068aa62af5c5297b388b26e8e))
* **memory:** delete a memory file for every machine, keeping or erasing its versions (protostar-cli[#164](https://github.com/voidprojectssoftware/protostar-registry/issues/164)) ([#122](https://github.com/voidprojectssoftware/protostar-registry/issues/122)) ([a8e4c05](https://github.com/voidprojectssoftware/protostar-registry/commit/a8e4c054c365263391a4f6e599ef1e9b8d753eac))
* **sessions:** delete a session for good, and refuse to take it back (protostar-cli[#166](https://github.com/voidprojectssoftware/protostar-registry/issues/166)) ([#121](https://github.com/voidprojectssoftware/protostar-registry/issues/121)) ([00946d3](https://github.com/voidprojectssoftware/protostar-registry/commit/00946d39b2eeb2b7cbbda924bfc06c33d41f8104))

## [0.7.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.6.0...v0.7.0) (2026-12-14)


### Features

* **memory:** a pull can record the files a checkout took, so every machine holding a file is listed ([#101](https://github.com/voidprojectssoftware/protostar-registry/issues/101)) ([#114](https://github.com/voidprojectssoftware/protostar-registry/issues/114)) ([f9a2dec](https://github.com/voidprojectssoftware/protostar-registry/commit/f9a2deced94f12d95d7e34da7886738d642f3532))

## [0.6.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.5.0...v0.6.0) (2026-12-13)


### Features

* **memory:** write a memory file by project id, refusing a stale base (protostar-cli[#164](https://github.com/voidprojectssoftware/protostar-registry/issues/164)) ([#109](https://github.com/voidprojectssoftware/protostar-registry/issues/109)) ([18e802b](https://github.com/voidprojectssoftware/protostar-registry/commit/18e802b60b6f930ca7f02936aa3f81af07680247))
* **skills:** a skill can be read with its secrets redacted (protostar-cli[#165](https://github.com/voidprojectssoftware/protostar-registry/issues/165)) ([#110](https://github.com/voidprojectssoftware/protostar-registry/issues/110)) ([1a002e0](https://github.com/voidprojectssoftware/protostar-registry/commit/1a002e0c4faed989b15505adc7bd7a181eeb8a29))


### Bug Fixes

* **clusters:** a stand-in's cluster memberships follow it to the repo's project ([#107](https://github.com/voidprojectssoftware/protostar-registry/issues/107)) ([#112](https://github.com/voidprojectssoftware/protostar-registry/issues/112)) ([4f12cf9](https://github.com/voidprojectssoftware/protostar-registry/commit/4f12cf9e2c10976278dffff20e81afb4d0012d43))
* **projects:** resolve, link and unlink refuse a body without facts with 400 ([#103](https://github.com/voidprojectssoftware/protostar-registry/issues/103)) ([#111](https://github.com/voidprojectssoftware/protostar-registry/issues/111)) ([6d83076](https://github.com/voidprojectssoftware/protostar-registry/commit/6d8307624bd33d406f9e90fa41553afdb4bd4b7e))

## [0.5.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.4.0...v0.5.0) (2026-12-12)


### Features

* **clusters:** group skills, agents and projects under a name (protostar-cli[#159](https://github.com/voidprojectssoftware/protostar-registry/issues/159)) ([#105](https://github.com/voidprojectssoftware/protostar-registry/issues/105)) ([e9e23b2](https://github.com/voidprojectssoftware/protostar-registry/commit/e9e23b2ebdb0356c166ed3e03dc8bcb045089bf9))

## [0.4.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.3.0...v0.4.0) (2026-12-12)


### Features

* **identity:** access tokens for machines without a browser (protostar-cli[#158](https://github.com/voidprojectssoftware/protostar-registry/issues/158)) ([#102](https://github.com/voidprojectssoftware/protostar-registry/issues/102)) ([cc08441](https://github.com/voidprojectssoftware/protostar-registry/commit/cc08441fb27f00553048d1b653cd9f7b502fb670))

## [0.3.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.2.0...v0.3.0) (2026-12-10)


### Features

* **agents:** removed names carry each version's content hash (cli[#141](https://github.com/voidprojectssoftware/protostar-registry/issues/141)) ([#93](https://github.com/voidprojectssoftware/protostar-registry/issues/93)) ([59982ac](https://github.com/voidprojectssoftware/protostar-registry/commit/59982ac8782d3c4cd1783165f7de07b955ee825c))
* **identity:** plain HTTP on loopback in Development, no chooser for one provider, token-key file mode ([#98](https://github.com/voidprojectssoftware/protostar-registry/issues/98)) ([#99](https://github.com/voidprojectssoftware/protostar-registry/issues/99)) ([f44bd61](https://github.com/voidprojectssoftware/protostar-registry/commit/f44bd61b07f585c996d9214d4ef108f5cd8fa682))


### Bug Fixes

* **sessions:** a session's agents and skills match only what held the name then ([#90](https://github.com/voidprojectssoftware/protostar-registry/issues/90)) ([#95](https://github.com/voidprojectssoftware/protostar-registry/issues/95)) ([2471dff](https://github.com/voidprojectssoftware/protostar-registry/commit/2471dffde0eb032864964b051fec279177830958))

## [0.2.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.1.0...v0.2.0) (2026-11-23)


### Features

* **agents:** back up custom agents as a sibling module (voidprojectssoftware/protostar-cli[#124](https://github.com/voidprojectssoftware/protostar-registry/issues/124)) ([#86](https://github.com/voidprojectssoftware/protostar-registry/issues/86)) ([f9d0b3b](https://github.com/voidprojectssoftware/protostar-registry/commit/f9d0b3bba3d991594acfca2c8fe914a992466b5e))
* **agents:** record the custom agents a session used, and search and download agents (voidprojectssoftware/protostar-cli[#126](https://github.com/voidprojectssoftware/protostar-registry/issues/126)) ([#87](https://github.com/voidprojectssoftware/protostar-registry/issues/87)) ([5149db0](https://github.com/voidprojectssoftware/protostar-registry/commit/5149db05c866829b26de86f74aee109c18415e65))
* **deploy:** run the registry in production from a container image ([#60](https://github.com/voidprojectssoftware/protostar-registry/issues/60)) ([#61](https://github.com/voidprojectssoftware/protostar-registry/issues/61)) ([a246831](https://github.com/voidprojectssoftware/protostar-registry/commit/a24683187fb7096fcb65cd4127af41158beadb45))
* **memory:** back up agent memory per project, versioned by content (protostar-cli[#45](https://github.com/voidprojectssoftware/protostar-registry/issues/45)) ([#63](https://github.com/voidprojectssoftware/protostar-registry/issues/63)) ([5ce9481](https://github.com/voidprojectssoftware/protostar-registry/commit/5ce94813e311fd007d1d02b79b06efe648e0b269))
* **memory:** download a project's memory files for pull (protostar-cli[#46](https://github.com/voidprojectssoftware/protostar-registry/issues/46)) ([#64](https://github.com/voidprojectssoftware/protostar-registry/issues/64)) ([c50567e](https://github.com/voidprojectssoftware/protostar-registry/commit/c50567ea56ed5cb2004afd5c76dbb754a086e946))
* **memory:** keep each version's base and record deletions of pulled files (protostar-cli[#47](https://github.com/voidprojectssoftware/protostar-registry/issues/47)) ([#65](https://github.com/voidprojectssoftware/protostar-registry/issues/65)) ([17ecef7](https://github.com/voidprojectssoftware/protostar-registry/commit/17ecef7a57e0f4a77fbfc44b737bbe202349719d))
* **memory:** read a project's memory with secrets redacted ([#13](https://github.com/voidprojectssoftware/protostar-registry/issues/13)) ([#77](https://github.com/voidprojectssoftware/protostar-registry/issues/77)) ([94f2f98](https://github.com/voidprojectssoftware/protostar-registry/commit/94f2f9865e3cf6de6929653f5b55a80693a3899d))
* **meta:** list capabilities in /v1/meta ([#15](https://github.com/voidprojectssoftware/protostar-registry/issues/15)) ([#73](https://github.com/voidprojectssoftware/protostar-registry/issues/73)) ([19cc91c](https://github.com/voidprojectssoftware/protostar-registry/commit/19cc91c483ce30a2ecd93eae777dd734b931b5ce))
* **search:** one owner-scoped index over sessions and memory, with secrets redacted ([#66](https://github.com/voidprojectssoftware/protostar-registry/issues/66)) ([#67](https://github.com/voidprojectssoftware/protostar-registry/issues/67)) ([739a849](https://github.com/voidprojectssoftware/protostar-registry/commit/739a849c1e7d4f68e20ede36fea91af79e650481))
* **sessions:** list the skills a session used, with inferred versions ([#14](https://github.com/voidprojectssoftware/protostar-registry/issues/14)) ([#76](https://github.com/voidprojectssoftware/protostar-registry/issues/76)) ([cf05308](https://github.com/voidprojectssoftware/protostar-registry/commit/cf053086870677e9f3fcfe6a8614b19f32d126e3))
* **sessions:** look up transcripts by key prefix ([#74](https://github.com/voidprojectssoftware/protostar-registry/issues/74)) ([#75](https://github.com/voidprojectssoftware/protostar-registry/issues/75)) ([7589268](https://github.com/voidprojectssoftware/protostar-registry/commit/7589268691727c247628a3cec86cdda3c8d518bb))
* **sessions:** read a transcript with secrets redacted ([#18](https://github.com/voidprojectssoftware/protostar-registry/issues/18)) ([#72](https://github.com/voidprojectssoftware/protostar-registry/issues/72)) ([862099e](https://github.com/voidprojectssoftware/protostar-registry/commit/862099e1c579b92a7d898532b2a57f8c3519adca))
* **sessions:** reprocess stored sessions when the parser improves ([#12](https://github.com/voidprojectssoftware/protostar-registry/issues/12)) ([#71](https://github.com/voidprojectssoftware/protostar-registry/issues/71)) ([8e1a5b7](https://github.com/voidprojectssoftware/protostar-registry/commit/8e1a5b721d0f1d6cc397cc099dbc5e929c233b1e))
* **skills:** removed names carry each version's content hash (cli[#128](https://github.com/voidprojectssoftware/protostar-registry/issues/128)) ([#89](https://github.com/voidprojectssoftware/protostar-registry/issues/89)) ([b297011](https://github.com/voidprojectssoftware/protostar-registry/commit/b2970119a1484095a015000151519c8d3ec279c8))


### Bug Fixes

* **migrations:** no misleading Error on a first start against an empty database ([#69](https://github.com/voidprojectssoftware/protostar-registry/issues/69)) ([#70](https://github.com/voidprojectssoftware/protostar-registry/issues/70)) ([ccec97e](https://github.com/voidprojectssoftware/protostar-registry/commit/ccec97eed80f71f741fbe623e75b9432c6e9df44))
* **search:** close the redactor's leaks and make it linear ([#78](https://github.com/voidprojectssoftware/protostar-registry/issues/78), [#79](https://github.com/voidprojectssoftware/protostar-registry/issues/79), [#80](https://github.com/voidprojectssoftware/protostar-registry/issues/80)) ([#83](https://github.com/voidprojectssoftware/protostar-registry/issues/83)) ([ebdae9d](https://github.com/voidprojectssoftware/protostar-registry/commit/ebdae9d10820281addfbfcdba201031789971ab1))
* **sessions:** infer the version the capture hook pushed just after a skill's use ([#81](https://github.com/voidprojectssoftware/protostar-registry/issues/81)) ([#82](https://github.com/voidprojectssoftware/protostar-registry/issues/82)) ([23ec296](https://github.com/voidprojectssoftware/protostar-registry/commit/23ec296becc66e99be7bf3786180d5ddb7eb66ae))

## [0.1.0](https://github.com/voidprojectssoftware/protostar-registry/compare/v0.0.1...v0.1.0) (2026-11-20)


### Features

* **identity:** Development-only local dev user sign-in ([#20](https://github.com/voidprojectssoftware/protostar-registry/issues/20)) ([8b59b06](https://github.com/voidprojectssoftware/protostar-registry/commit/8b59b0698c41fdbbe0a358bce717dedd46062653))
* **projects:** project skills follow a folder when it is linked or unlinked ([#39](https://github.com/voidprojectssoftware/protostar-registry/issues/39)) ([#43](https://github.com/voidprojectssoftware/protostar-registry/issues/43)) ([7fd0b92](https://github.com/voidprojectssoftware/protostar-registry/commit/7fd0b921f2220e8153cb0f9fe733efd10558c0ee))
* **projects:** sessions belong to a project, the same on every machine (protostar-cli[#56](https://github.com/voidprojectssoftware/protostar-registry/issues/56)) ([#34](https://github.com/voidprojectssoftware/protostar-registry/issues/34)) ([051dd55](https://github.com/voidprojectssoftware/protostar-registry/commit/051dd55c2925fe83eb43eb05ae27d029994da308))
* **projects:** show which project a folder is in, and link or unlink it (protostar-cli[#57](https://github.com/voidprojectssoftware/protostar-registry/issues/57)) ([#37](https://github.com/voidprojectssoftware/protostar-registry/issues/37)) ([47fed0c](https://github.com/voidprojectssoftware/protostar-registry/commit/47fed0cdfd0ea5bd2d9ba9ee71bfa40b23be263c))
* registry API with GitHub-federated OpenIddict auth (PROT-7) ([59dc947](https://github.com/voidprojectssoftware/protostar-registry/commit/59dc947b0dba097d8d1dca3121154d3839dc3983))
* **sessions:** back up transcripts chunk by chunk to an S3-compatible store (protostar-cli[#14](https://github.com/voidprojectssoftware/protostar-registry/issues/14)) ([#25](https://github.com/voidprojectssoftware/protostar-registry/issues/25)) ([9a453ee](https://github.com/voidprojectssoftware/protostar-registry/commit/9a453ee1f29e2b6c40d4b22fb4b59cd032db9da6))
* **sessions:** look up many transcripts' positions in one request (protostar-cli[#68](https://github.com/voidprojectssoftware/protostar-registry/issues/68)) ([#46](https://github.com/voidprojectssoftware/protostar-registry/issues/46)) ([bbf40ba](https://github.com/voidprojectssoftware/protostar-registry/commit/bbf40ba9eb76dc9c7ae1effb25fcc5aff7d20ae6))
* **sessions:** sweep chunk blobs orphaned by a lost append race ([#26](https://github.com/voidprojectssoftware/protostar-registry/issues/26)) ([#32](https://github.com/voidprojectssoftware/protostar-registry/issues/32)) ([b178e49](https://github.com/voidprojectssoftware/protostar-registry/commit/b178e49f21f1c2952fdab38e19f1da13125800ee))
* sign-in provider chooser, API docs, and dashboard URLs (PROT-7) ([#2](https://github.com/voidprojectssoftware/protostar-registry/issues/2)) ([7667638](https://github.com/voidprojectssoftware/protostar-registry/commit/7667638251a1a063516aa01f68e87793cafaaf8c))
* **skills:** key project skills by project as well as name ([#30](https://github.com/voidprojectssoftware/protostar-registry/issues/30)) ([#38](https://github.com/voidprojectssoftware/protostar-registry/issues/38)) ([70f08d4](https://github.com/voidprojectssoftware/protostar-registry/commit/70f08d4a241b4e162401ca160ece15073d04bffe))
* **skills:** list my skills and download a version ([#22](https://github.com/voidprojectssoftware/protostar-registry/issues/22), [#23](https://github.com/voidprojectssoftware/protostar-registry/issues/23)) ([#22](https://github.com/voidprojectssoftware/protostar-registry/issues/22)) ([e9f7ed1](https://github.com/voidprojectssoftware/protostar-registry/commit/e9f7ed1ea4f9eb2f761e7cf7a90f8baba61c0588))
* **skills:** rename or delete a registry skill ([#44](https://github.com/voidprojectssoftware/protostar-registry/issues/44)) ([#45](https://github.com/voidprojectssoftware/protostar-registry/issues/45)) ([678ff6f](https://github.com/voidprojectssoftware/protostar-registry/commit/678ff6fcbfe48411f2707045fa726e302d093094))


### Bug Fixes

* **projects:** parallel attaches no longer deadlock, and the link and rename clash races log at Debug ([#48](https://github.com/voidprojectssoftware/protostar-registry/issues/48)) ([#50](https://github.com/voidprojectssoftware/protostar-registry/issues/50)) ([c719b54](https://github.com/voidprojectssoftware/protostar-registry/commit/c719b54a33cce53893e91c4fc90f438ecabcfdad))
* **sessions:** a transcript list filter with a non-UTC offset is read as UTC, not a 500 ([#53](https://github.com/voidprojectssoftware/protostar-registry/issues/53)) ([#54](https://github.com/voidprojectssoftware/protostar-registry/issues/54)) ([e2d8470](https://github.com/voidprojectssoftware/protostar-registry/commit/e2d84708eb4a3d2034f8d343dd97a64450592819))
* **sessions:** concurrent machine registration succeeds, and unknown machine/transcript get stable problem types ([#40](https://github.com/voidprojectssoftware/protostar-registry/issues/40)) ([#41](https://github.com/voidprojectssoftware/protostar-registry/issues/41)) ([461013d](https://github.com/voidprojectssoftware/protostar-registry/commit/461013d93a24f06c2a343b35b76aa20249481d1d))
* **sessions:** handled insert races no longer log at Error, and the all-zeros machine id is a 400 ([#42](https://github.com/voidprojectssoftware/protostar-registry/issues/42)) ([#47](https://github.com/voidprojectssoftware/protostar-registry/issues/47)) ([e088457](https://github.com/voidprojectssoftware/protostar-registry/commit/e088457763af426776876e0fb2b254582743e9d9))
* **sessions:** store every timestamp as UTC, so a transcript with a non-UTC offset backs up ([#56](https://github.com/voidprojectssoftware/protostar-registry/issues/56)) ([#57](https://github.com/voidprojectssoftware/protostar-registry/issues/57)) ([c6c0f0b](https://github.com/voidprojectssoftware/protostar-registry/commit/c6c0f0b3fc96fd1994f3d25b592f8c907c35acff))
* **skills:** a push based on an older version is refused as stale instead of stacked on top ([#52](https://github.com/voidprojectssoftware/protostar-registry/issues/52)) ([#55](https://github.com/voidprojectssoftware/protostar-registry/issues/55)) ([7a4a696](https://github.com/voidprojectssoftware/protostar-registry/commit/7a4a696e6aa8aa5a098af86bd5fbb52a0e82b849))
* **skills:** the registry remembers deleted and renamed skill names, and refuses a push from a copy of one ([#58](https://github.com/voidprojectssoftware/protostar-registry/issues/58)) ([#59](https://github.com/voidprojectssoftware/protostar-registry/issues/59)) ([f6990de](https://github.com/voidprojectssoftware/protostar-registry/commit/f6990de527c83a7edb4d3291c4509ff95507bb30))
