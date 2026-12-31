# 网页传歌的自动测试（MPC-750）

用真的浏览器打开网页，连接真的宿主进程（`tests/MusicShare.TestHost`）。用例名里的编号对应测试用例 v2.0。

```
dotnet build tests/MusicShare.TestHost -c Release
cd tests/browser
npm ci
npm test                                        # 全部，约 8 分钟
npm test -- --test-name-pattern=TC-750-200      # 只跑一条
```

| 环境变量 | 作用 |
|---|---|
| `WMP_BROWSER` | `chrome` 或 `msedge`，用本机安装的正式版。不设时用 Playwright 的 Chromium，先执行 `npx playwright-core install chromium` |
| `WMP_FULL` | 设为 1 时，030 按用例保持 5 分钟（平时 1 分钟）。正式执行时要设 |
| `WMP_TEST_TEMP` | 测试文件放在哪里，默认 `tests/browser/.tmp`。要有约 15 GB，不要放在内存盘上 |

- 夸克的网页行为靠改写浏览器标识得到，下载程序由 `lib/phone.js` 扮演，**不能代替真机**。
- 断网、限速、丢回应由 `lib/relay.js` 完成。它是浏览器的代理，网址和 `Host` 仍是软件显示的地址。
- 直接存入时，本地文件夹用浏览器的私有存储代替（`lib/local.js`）。真的选择框、授权提示、`.crswap` 和磁盘写满都测不到，**要在 Windows 真机上测**。

## 不在浏览器里跑的用例

这 72 条由 `MusicShare.Tests`、`MusicCore.Tests`、`tests/web/core.test.js` 和 `build.yml` 检查，每次推送都在 CI 上运行。一条用例对应几个测试时，全部通过才算通过。

| 用例编号（TC-750-） | 测试名 |
|---|---|
| 006 | `CaseStepTests.Process_ListensOnlyOnTheShownPort_AndOnlyWhileOn`<br>`ServerTests.Listening_OnlyWhileOn` |
| 019 | `LanAddressProviderTests.MixedAdapters_OnlyLanAddressesAreShown_WithTheirNetworkNames` |
| 022 | `ServerTests.BusyPort_MovesToAnother_AndReturnsOnceItIsFree`<br>`CaseGapTests.ReturningToTheOriginalPort_StillServesThePage` |
| 023 | `ServerTests.NoPortAtAll_FailsWithPortUnavailable_AndStaysOff`<br>`ShareTextsTests.ForStartError_EveryError_HasItsOwnChineseTextWithoutErrorCodes` |
| 026 | `ConnectionGateTests.OnlySameSubnetSourcesAreAllowed` |
| 027 | `ConnectionGateTests.SubnetBoundaries` |
| 028 | `CaseStepTests.EveryIpv6AddressOfThisComputer_IsRefused`<br>`ConnectionGateTests.Ipv6Sources_AreRejected`<br>`ServerTests.Ipv6_IsNotListened` |
| 034 | `QrMatrixTests.TheCodeReadsBackAsTheAddress` |
| 039 | `AuthApiTests.EverythingButTheTwoPublicApis_NeedsASession`<br>`CaseGapTests.WithoutASession_RealSongsAndRunningTransfers_AreOutOfReach` |
| 042 | `AuthApiTests.WrongCodes_CountDown_ThenLock`<br>`AuthTests.FourWrongThenRight_IsAccepted_AndTheCountStartsOver`<br>`AuthTests.FifthWrong_LocksThatDeviceForFiveMinutes` |
| 043 | `AuthApiTests.GlobalLimit_RefusesNewDevices_ButNotLoggedInOnes`<br>`CaseStepTests.WhileOthersAreLocked_ALoggedInDeviceListsAndDownloads` |
| 044 | `AuthApiTests.GlobalLimit_RefusesNewDevices_ButNotLoggedInOnes`<br>`AuthTests.ThirtyWrongWithinTenMinutes_RefusesEveryDeviceForTenMinutes`<br>`CaseStepTests.WhileOthersAreLocked_ALoggedInDeviceListsAndDownloads` |
| 048 | `UploadTests.UnsupportedFormat_IsRefused_EvenWithoutThePage` |
| 049 | `LargeFileTests.UpToTwoGigabytes_IsStoredCompletely`<br>`UploadTests.TwoGigabytes_IsTheLimit` |
| 053 | `UploadTests.SameContent_IsNotStoredAgain_WhateverItsNameOrFolder` |
| 054 | `UploadTests.SameSizeDifferentContent_IsStored` |
| 058 | `CaseStepTests.NameDifferingOnlyInCase_LeavesTheOriginalAlone`<br>`UploadTests.NamesDifferingOnlyInCase_AreTheSameName` |
| 059 | `LargeFileTests.SameLargeFileFromThreeDevices_IsStoredOnce_TwentyTimes`<br>`UploadTests.SeveralDevicesAtOnce_KeepOneCopyOfTheSameContent_AndAllOfDifferentOnes` |
| 060 | `LargeFileTests.SameNameFromThreeDevices_KeepsAllThreeContents`<br>`UploadTests.SeveralDevicesAtOnce_KeepOneCopyOfTheSameContent_AndAllOfDifferentOnes` |
| 065 | `UploadTests.DiskSpace_KeepsTwoHundredMegabytes`<br>`UploadTests.DiskSpace_CountsWhatOtherUploadsStillNeed` |
| 066 | `LargeFileTests.PartialUpload_IsNeverListed_EvenAfterTheConnectionDrops`<br>`UploadTests.PartialUpload_IsInvisibleToTheLibraryScan` |
| 067 | `KilledHostTests.KilledHalfway_LeavesNoPartialSong_AndTheNextStartCleansUp` |
| 068 | `CaseStepTests.HostileNames_ChangeNothingOutsideTheFolder`<br>`UploadTests.HostileNames_StayInsideTheFolder` |
| 069 | `CaseStepTests.UnusualNames_KeepContentAndExtension`<br>`CaseStepTests.TwoHundredAndFiftyChineseCharacters_AreCut_KeepingContentAndExtension`<br>`UploadTests.UnusualNames_AreKept`<br>`UploadTests.VeryLongName_IsCut_KeepingTheExtension` |
| 074 | `PlayerViewModelUploadTests.Upload_AlreadyInLibrary_IsNotAddedAgain` |
| 106 | `core.test.js`：「每个错误码都有自己的提示」「选中时就能判断的跳过原因」 |
| 120 | `build.yml` 的步骤「检查单文件发布目录只有一个 exe（FR-012 ①）」 |
| 123 | `ServerTests.SourceOutsideTheSubnet_IsDroppedBeforeTheHandshake` |
| 124 | `ServerTests.NoLan_StaysOn_AndShowsTheAddressOnceThereIsOne` |
| 126 | `AuthApiTests.SwitchingFolder_KeepsCodeAndSession_ButChangesGeneration`<br>`DownloadTests.SwitchingFolder_WhileWaiting_VoidsTheAddress`<br>`SongListTests.SwitchingFolder_ListsTheNewOne_AndOldIdsStopWorking` |
| 127 | `PlayerViewModelUploadTests.Upload_WhilePlaying_KeepsPlaylistAndPlayOrder` |
| 128 | `PlayerViewModelUploadTests.Upload_DuringScanAndMetadataRead_IsAddedOnce_AndStaysOutOfThePlaylist`<br>`PlayerViewModelUploadTests.Upload_SortedByTitle_IsPlacedByItsRealTitle` |
| 129 | `CaseStepTests.FilesThatAreNotAudio_AreStoredAsTheyAre`<br>`PlayerViewModelUploadTests.Upload_FilesThatAreNotAudio_AreListed_AndOthersStillHaveMetadata` |
| 137 | `UploadTests.ChangedFileOfTheSameSize_IsNotMistakenForTheOldContent` |
| 139 | `CaseStepTests.FilesBehindALinkedTemporaryFolder_AreUntouched`<br>`UploadTests.TemporaryFolderPointingOutside_IsNeitherCleanedNorWritten` |
| 143 | `CaseStepTests.DamagedCertificate_DoesNotStopTheFeature`<br>`ShareCertificateTests.DamagedFile_IsReplaced_AndTheReplacementIsStable` |
| 145 | `AuthTests.ThirtyWrongWithinTenMinutes_RefusesEveryDeviceForTenMinutes` |
| 151 | `UploadTests.AnotherSession_CanNeitherSeeNorCancelATransfer` |
| 154 | `DownloadTests.ProbeAlone_IsNeverDone` |
| 155 | `DownloadTests.ConfirmedAfterTheTimeout_StillFinishes` |
| 156 | `DownloadTests.QuarkSegments_AreDoneOnlyAfterTheLastOne` |
| 157 | `DownloadTests.MissingSegment_IsInterrupted_UntilItArrives` |
| 158 | `DownloadTests.Resuming_FromWhatWasReceived_IsDoneAfterTwoQuietSeconds` |
| 159 | `DownloadTests.OneRequest_GetsTheLastPartOnlyAfterThreeSeconds` |
| 160 | `DownloadTests.TwoDownloads_AreCountedSeparately` |
| 161 | `DownloadTests.Cancelled_WhileWaiting_GivesNothingAfterwards`<br>`DownloadTests.Cancelled_WhileSending_DropsTheConnection` |
| 162 | `ByteCoverageTests.RandomSegmentedDownloads_NeverDisagreeWithThePhone` |
| 163 | `DownloadTests.ProbeAlone_IsNeverDone`<br>`DownloadTests.MissingSegment_IsInterrupted_UntilItArrives`<br>`DownloadTests.FirstRequest_CountsOnlyIfItStaysThreeSeconds`<br>`DownloadTests.Address_LastsThirtyMinutes` |
| 164 | `CaseStepTests.EveryFormat_IsSentAsAPlainFile`<br>`CaseStepTests.AfterTheSeventeenthConnection_AllSixteenFinish`<br>`DownloadTests.Head_DoesNotChangeAnything`<br>`DownloadTests.Response_HasDownloadHeaders_AndTheChineseName`<br>`DownloadTests.Range_OutsideTheFile_Is416`<br>`DownloadTests.IfRange_ThatDoesNotMatch_GivesTheWholeFile`<br>`DownloadTests.ChangedOrDeletedFile_IsNeverSent`<br>`DownloadTests.SeventeenthConnection_IsRefused_AndTheOthersGoOn` |
| 165 | `CaseStepTests.AfterRestarting_LoggingInAgain_DownloadsNormally`<br>`DownloadTests.Address_WorksOnlyForTheSessionThatAskedForIt` |
| 166 | `core.test.js`：「① 电脑 Chrome、Edge 在 Windows、macOS、Chrome OS 上直接存入」「② Linux 上用鼠标的 Chrome、Edge 直接存入」「③～⑦ 其他情况由浏览器自己下载」 |
| 183 | `DownloadTests.SwitchingFolder_WhileWaiting_VoidsTheAddress`<br>`DownloadTests.ActiveTransfers_DropsWhenTheWaitTimesOut` |
| 203 | `ConnectionLimitTests.OneSource_GetsAtMost48Connections_AndOthersAreUnaffected`<br>`ConnectionLimitTests.ReachingTheLimit_IsLoggedOncePerMinute`<br>`ConnectionGateTests.EachSource_IsLimitedSeparately` |
| 204 | `SecurityCaseTests.WhileOneDeviceHoldsItsConnections_AnotherUsesThePageNormally` |
| 205 | `SecurityCaseTests.AllSourcesTogether_GetAtMost200Connections` |
| 206 | `ConnectionLimitTests.ResponsesNotBeingRead_DisconnectAfter15Seconds`<br>`ConnectionGateTests.StalledWrite_IsAbortedAfterTheLimit`<br>`ConnectionGateTests.WriteThatGoesThrough_StopsTheTimer` |
| 207 | `IdleConnectionTests.IdleConnections_AreClosedAfter30Seconds` |
| 208 | `DownloadTests.PausedForFourMinutes_ThenResumed_IsComplete`<br>`DownloadTests.UnreadTailAfterTheRequestEnded_SurvivesAOneMinutePause` |
| 209 | `ConnectionGateTests.AfterTheConnectionIsHandled_ItIsAbortedOnceTheLimitPasses`<br>`ConnectionGateTests.HandledConnection_CanBeCollected_WhileItsTimerIsStillPending`<br>`ConnectionGateTests.UnreadConnection_IsStillAbortedAfterACollection` |
| 210 | `JsonInputTests.Login_AnswersBadFormat_AndDoesNotCountAsAWrongCode` |
| 211 | `JsonInputTests.OtherEndpoints_AnswerBadRequest_WithoutLogging` |
| 212 | `UploadTests.RepeatedServerErrors_AreLoggedOncePerMinute`<br>`LogLimiterTests.SameKey_IsAllowedOncePerMinute`<br>`LogLimiterTests.RemembersAtMost256Keys` |
| 213 | `MetadataStackTests.DeeplyNestedMp4Boxes_OnlyShowTheFileName`<br>`MetadataStackTests.DeeplyNestedChapterFrames_OnlyShowTheFileName`<br>`MetadataStackTests.DeeplyNestedWmaHeaderExtensions_OnlyShowTheFileName` |
| 214 | `MetadataLimitTests`（6 个测试）<br>`MetadataStackTests.OrdinaryChapters_DoNotGetInTheWay` |
| 215 | `PlayerViewModelUploadTests.SongThatTakesTooLong_IsLeftAfter30Seconds_AndNotReadAgain`<br>`MetadataReaderTests.AfterThirtySeconds_ItStopsWaiting_AndTheTrackCountsAsRead` |
| 216 | `SonglistDetailViewModelMetadataTests.LoadMetadataAsync_SlowSong_IsLeftAfter30Seconds_AndKeepsItsCache` |
| 217 | `MetadataReaderTests.AtMostFourThreads_TheFifthReadWaitsForATurn`<br>`MetadataReaderTests.WithFourStuckReads_TheNextIsNotStarted_UntilOneFinishes`<br>`MetadataReaderTests.FailureAfterTheTimeout_LeavesNoUnobservedException`<br>`MetadataReaderTests.ReadsRunOnBackgroundThreadsBelowNormalPriority` |
| 218 | `SecurityCaseTests.AfterAnotherDeviceCancels505Downloads_AWaitingOneStillDelivers`<br>`DownloadRegistryTests`（3 个测试）<br>`TransferRegistryTests.OneSessionFillingTheTable_DoesNotPushOutAnotherSessionsResult` |
| 219 | `DownloadTests.CancelledDownloads_StopHashing_SoOthersGetTheirHashAtOnce` |
| 220 | `LanAddressProviderTests.CorporateVpnAdapters_AreExcludedByDescription`<br>`LanAddressProviderTests.LanVirtualAdapters_AreStillShown` |
| 221 | `HashCacheTests.CancelledHash_LeavesNoUnobservedException` |
| 222 | `build.yml` 的步骤「检查打进包里的 .NET 运行时版本」 |

- 066、067 用 100 MB 的文件代替用例里的 1 GB，164 第 7 步用 8 MB：结果和文件大小无关。
- 069 的 250 个汉字只能在 Windows 上测（Linux 的文件名最长 255 字节），本机显示为「已跳过」。
