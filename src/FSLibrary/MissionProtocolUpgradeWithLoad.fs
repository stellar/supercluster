// Copyright 2022 Stellar Development Foundation and contributors. Licensed
// under the Apache License, Version 2.0. See the COPYING file at the root
// of this distribution or at http://www.apache.org/licenses/LICENSE-2.0

module MissionProtocolUpgradeWithLoad

open StellarCorePeer
open StellarCoreSet
open StellarMissionContext
open StellarFormation
open StellarStatefulSets
open StellarSupercluster
open StellarCoreHTTP

let protocolUpgradeWithLoad (context: MissionContext) =
    let coreSet =
        MakeLiveCoreSet
            "core"
            { CoreSetOptions.GetDefault context.image with
                  invariantChecks = AllInvariantsExceptEvents
                  // Close ledgers every 5 s, so 1000-tx sets hold ~200 tx/s
                  // and a modest tx rate is enough to keep the queue full.
                  accelerateTime = false
                  dumpDatabase = false
                  updateSorobanCosts = Some(true)
                  // Set `quorumSetConfigType` to `RequireAutoQset` as an extra
                  // check that this mission uses the application-specific
                  // nomination leader election protocol.
                  quorumSetConfigType = RequireAutoQset }

    let context =
        { context.WithSmallLoadgenOptions with
              coreResources = UpgradeResources
              numAccounts = 20000
              numTxs = 30000
              txRate = 400
              skipLowFeeTxs = true
              genesisTestAccountCount = Some 20000 }

    context.Execute
        [ coreSet ]
        None
        (fun (formation: StellarFormation) ->
            formation.WaitUntilSynced [ coreSet ]
            let networkCfg = formation.NetworkCfg
            let peer = networkCfg.GetPeer coreSet 0
            let latestProtocol = peer.GetSupportedProtocolVersion()

            formation.UpgradeProtocol [ coreSet ] (latestProtocol - 1)
            formation.UpgradeMaxTxSetSize [ coreSet ] 1000

            formation.ScheduleProtocolUpgrade [ coreSet ] latestProtocol (System.DateTime.Now.AddSeconds(20.0))
            formation.RunLoadgen coreSet context.GeneratePaymentLoad
            formation.UpgradeSorobanLedgerLimitsWithMultiplier [ coreSet ] 100
            formation.RunLoadgen coreSet { context.GenerateSorobanUploadLoad with txrate = 1; txs = 200 })
