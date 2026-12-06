// Copyright 2022 Stellar Development Foundation and contributors. Licensed
// under the Apache License, Version 2.0. See the COPYING file at the root
// of this distribution or at http://www.apache.org/licenses/LICENSE-2.0

module MissionLoadGenerationWithTxSetLimit

open StellarCoreSet
open StellarMissionContext
open StellarFormation
open StellarStatefulSets
open StellarSupercluster
open StellarCoreHTTP

let loadGenerationWithTxSetLimit (context: MissionContext) =
    let coreSet =
        MakeLiveCoreSet
            "core"
            { CoreSetOptions.GetDefault context.image with
                  invariantChecks = AllInvariantsExceptEvents
                  // Close ledgers every 5 s, so 1000-tx sets hold ~200 tx/s
                  // and a modest tx rate is enough to keep the queue full.
                  accelerateTime = false
                  dumpDatabase = false
                  updateSorobanCosts = Some(true) }

    let context =
        { context.WithSmallLoadgenOptions with
              // Use the same resources as ProtocolUpgradeWithLoad, which runs
              // at the same rate.
              coreResources = UpgradeResources
              numAccounts = 50000
              numTxs = 30000
              txRate = 400
              skipLowFeeTxs = true
              genesisTestAccountCount = Some 50000 }

    context.Execute
        [ coreSet ]
        None
        (fun (formation: StellarFormation) ->
            formation.WaitUntilSynced [ coreSet ]
            formation.UpgradeProtocolToLatest [ coreSet ]
            formation.UpgradeMaxTxSetSize [ coreSet ] 1000

            formation.RunLoadgen coreSet context.GeneratePaymentLoad
            formation.UpgradeSorobanLedgerLimitsWithMultiplier [ coreSet ] 100
            formation.RunLoadgen coreSet { context.GenerateSorobanUploadLoad with txrate = 1; txs = 200 })
