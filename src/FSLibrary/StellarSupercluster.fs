// Copyright 2019 Stellar Development Foundation and contributors. Licensed
// under the Apache License, Version 2.0. See the COPYING file at the root
// of this distribution or at http://www.apache.org/licenses/LICENSE-2.0

module StellarSupercluster

open k8s
open k8s.Models
open k8s.KubeConfigModels

open Logging
open StellarDataDump
open StellarMissionContext
open StellarNetworkCfg
open StellarFormation
open StellarStatefulSets
open StellarCoreSet
open StellarKubeSpecs
open StellarNamespaceContent
open GatewayApiModels
open System
open System.Diagnostics

let ExpandHomeDirTilde (s: string) : string =
    if s.StartsWith("~/") then
        let upp = Environment.SpecialFolder.UserProfile
        let home = Environment.GetFolderPath(upp)
        home + s.Substring(1)
    else
        s

// The kubeconfig file to use, or None to use the pod's service account instead: when that file
// doesn't exist and we are running inside a cluster (e.g. the mission driver run as a pod).
let ResolveKubeConfigFile (cfgFile: string) : string option =
    let expanded = ExpandHomeDirTilde cfgFile

    if not (IO.File.Exists expanded) && KubernetesClientConfiguration.IsInCluster() then
        None
    else
        Some expanded

// Points kubectl and helm shell-outs at the same cluster ConnectToCluster uses: the kubeconfig
// file, or, in-cluster, no KUBECONFIG at all, so they use the pod's service account themselves.
let SetKubeConfigEnvForShellOuts (cfgFile: string) =
    Environment.SetEnvironmentVariable("KUBECONFIG", Option.toObj (ResolveKubeConfigFile cfgFile))

type ProcResult =
    | RanSuccess
    | RanWithError of int
    | DidNotRun
    | DidNotComplete of couldStop: bool

let private newKubeClient (clientConfig: KubernetesClientConfiguration) : Kubernetes =
    // Disable HTTP2 to avoid intermittent issues with the cluster
    clientConfig.DisableHttp2 <- true
    // Rides out apiserver 429s for every call this client makes, and must stay
    // well under clientConfig.HttpClientTimeout (100s), which bounds the whole
    // handler chain and surfaces as a TaskCanceledException that loses the 429.
    new k8s.Kubernetes(clientConfig, new ApiRateLimit.ThrottleRetryHandler(System.TimeSpan.FromSeconds 60.0))

// Connects with the pod's service account. The client re-reads the projected
// token as the kubelet rotates it, so long missions outlive the token's expiry.
let private connectInCluster (nsOpt: string option) : (Kubernetes * string) =
    LogInfo "Connecting to cluster using the in-cluster service account"
    let clientConfig = KubernetesClientConfiguration.InClusterConfig()

    let ns =
        match nsOpt with
        | Some ns ->
            LogInfo "Using explicit namespace '%s'" ns
            ns
        | None ->
            let ns = clientConfig.Namespace.Trim()
            LogInfo "Using namespace '%s' from the service account" ns
            ns

    (newKubeClient clientConfig, ns)

// Loads a config file and builds a Kubernetes client object connected to the
// cluster described by it. Takes an optional explicit namespace and returns a
// resolved namespace, which will be taken from the config file if no explicit
// namespace is provided.
let private connectWithKubeConfig (cfgFileExpanded: string) (nsOpt: string option) : (Kubernetes * string) =
    let runKubectl (args: List<string>) (sensitiveArgs: List<string>) : ProcResult =
        let args = [ "--kubeconfig"; cfgFileExpanded ] @ args

        LogInfo
            "Attempting to run `kubectl %s`"
            (System.String.Join(" ", args @ (sensitiveArgs |> List.map (fun _ -> "***"))))

        let startInfo = new ProcessStartInfo(FileName = "kubectl", UseShellExecute = false)

        args @ sensitiveArgs |> List.iter startInfo.ArgumentList.Add

        using
            (new Process(StartInfo = startInfo))
            (fun proc ->
                let started =
                    try
                        proc.Start() |> ignore
                        true
                    with :? ComponentModel.Win32Exception -> false

                if started then
                    // Swallow Ctrl+C in the parent while kubectl is running, so the
                    // SIGINT delivered to the foreground process group only stops
                    // kubectl and lets us decide what to do next.
                    let cancelHandler = ConsoleCancelEventHandler(fun _ e -> e.Cancel <- true)
                    Console.CancelKeyPress.AddHandler cancelHandler

                    try
                        if proc.WaitForExit(TimeSpan(0, 1, 0)) then
                            if proc.ExitCode = 0 then RanSuccess else RanWithError proc.ExitCode
                        else
                            proc.Kill()
                            DidNotComplete(proc.WaitForExit(TimeSpan(0, 1, 0)))
                    finally
                        Console.CancelKeyPress.RemoveHandler cancelHandler
                else
                    DidNotRun)


    let cfgFileInfo = IO.FileInfo(cfgFileExpanded)
    let cfgInit = k8s.KubernetesClientConfiguration.LoadKubeConfig(cfgFileInfo)

    LogInfo "Connecting to cluster using kubeconfig %s" cfgFileExpanded

    let ctx =
        Seq.tryFind (fun (c: Context) -> c.Name = cfgInit.CurrentContext) cfgInit.Contexts

    let ns =
        match nsOpt with
        | Some ns ->
            LogInfo "Using explicit namespace '%s'" ns
            ns
        | None ->
            match ctx with
            | Some c ->
                LogInfo "Using namespace '%s' from kubeconfig context '%s'" c.ContextDetails.Namespace c.Name
                c.ContextDetails.Namespace
            | None ->
                LogInfo "Using default namespace 'stellar-supercluster'"
                "stellar-supercluster"


    // Try updating the config if we are using OIDC authentication
    // We reset the id-token using kubectl, and then, try refreshing since the builtin refresh flow is a
    // little broken
    let newConfig =
        Some()
        // Get username from selected context
        |> Option.bind
            (fun _ ->
                match ctx with
                | Some c ->
                    try
                        let username = c.ContextDetails.User
                        LogInfo "Username is '%s'" username
                        Some username
                    with :? NullReferenceException ->
                        LogWarn "No context details for context with name '%s'" cfgInit.CurrentContext
                        None
                | None ->
                    LogWarn "Could not find context with name '%s'" cfgInit.CurrentContext
                    None)
        // Find user block for username
        |> Option.bind
            (fun username ->
                let users = cfgInit.Users |> Seq.where (fun (u: User) -> u.Name = username)

                match Seq.length users with
                | 1 -> Some(username, Seq.exactlyOne users)
                | n ->
                    LogWarn "Could not determine user block for '%s' (%d candidates)" username n
                    None)
        // Check that user uses oidc auth; if so, try resetting id-token
        |> Option.bind
            (fun (username, user) ->
                try
                    let provider = user.UserCredentials.AuthProvider
                    let authCfg = provider.Config

                    if provider.Name = "oidc" && authCfg.ContainsKey "refresh-token" then
                        LogInfo "User has oidc auth with refresh-token"

                        let initToken = if authCfg.ContainsKey "id-token" then Some(authCfg.Item "id-token") else None

                        match runKubectl [ "config"; "set-credentials"; username; "--auth-provider-arg"; "id-token=" ] [] with
                        | DidNotRun ->
                            LogWarn "Failed to run kubectl"
                            None
                        | RanWithError code ->
                            LogWarn "Ran, but got error code %d" code
                            None
                        | DidNotComplete killed ->
                            LogWarn "kubectl failed to complete within one minute"
                            if not killed then LogWarn "kubectl failed to be stopped"
                            None
                        | RanSuccess ->
                            LogInfo "Reset oidc id-token"
                            Some(username, initToken)
                    else
                        None
                with :? NullReferenceException -> None)
        // Attempt to refresh oidc id-token
        |> Option.bind
            (fun state ->
                let username, initToken = state

                match runKubectl [ "auth"; "whoami" ] [] with
                | RanSuccess ->
                    LogInfo "Successfully refreshed oidc token"
                    Some(k8s.KubernetesClientConfiguration.LoadKubeConfig cfgFileInfo)
                | _ ->
                    match initToken with
                    | Some init ->
                        LogWarn "Failed to refresh oidc token, attempting to restore id-token"

                        match runKubectl [ "config"; "set-credentials"; username; "--auth-provider-arg" ] [
                                  "id-token=" + init
                              ] with
                        | RanSuccess -> LogInfo "Successfully restored old id-token"
                        | _ -> LogWarn "Failed to restore old id-token"
                    | None -> LogWarn "Failed to refresh oidc token, no initial id-token to restore"

                    failwith "Could not refresh oidc token")

    let kCfg = Option.defaultValue cfgInit newConfig

    let clientConfig = KubernetesClientConfiguration.BuildConfigFromConfigObject(kCfg)
    (newKubeClient clientConfig, ns)

// Connects to the cluster from the kubeconfig file or, when that file doesn't
// exist and we run inside a cluster, with the pod's service account. Takes an
// optional explicit namespace and returns the resolved namespace.
let ConnectToCluster (cfgFile: string) (nsOpt: string option) : (Kubernetes * string) =
    match ResolveKubeConfigFile cfgFile with
    | Some cfgFileExpanded -> connectWithKubeConfig cfgFileExpanded nsOpt
    | None -> connectInCluster nsOpt

// Prints the stellar-core StatefulSets and Pods on the provided cluster
let PollCluster (kube: Kubernetes) (ns: string) =

    let sets = kube.ListNamespacedStatefulSet(namespaceParameter = ns)

    for s in sets.Items do
        LogInfo "StatefulSet: ns=%s name=%s replicas=%d" ns s.Metadata.Name s.Status.Replicas

    let jobs = kube.ListNamespacedJob(namespaceParameter = ns)

    for j in jobs.Items do
        LogInfo "Job: ns=%s name=%s condition=%O" ns j.Metadata.Name (Seq.last j.Status.Conditions)

    let pods = kube.ListNamespacedPod(namespaceParameter = ns)

    for p in pods.Items do
        LogInfo "Pod: ns=%s name=%s phase=%s IP=%s" ns p.Metadata.Name p.Status.Phase p.Status.PodIP

let DumpPodInfo (kube: Kubernetes) (apiRateLimit: int) (ns: string) =
    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (apiRateLimit)
    let pods = kube.ListNamespacedPod(namespaceParameter = ns)

    if pods <> null then
        LogInfo "There are %d pods in total" (Seq.length pods.Items)

        for p in pods.Items do
            let age =
                if p.Status.StartTime.HasValue then
                    System.DateTime.UtcNow.Subtract(p.Status.StartTime.Value).ToString(@"hh\:mm")
                else
                    "00:00"

            LogInfo "Pod: name=%s phase=%s age=%s (hr:min)" p.Metadata.Name p.Status.Phase age

// Create a per-run "anchor" ConfigMap and stash an owner reference to it on
// `nCfg.anchorOwnerRef` so every subsequent resource the mission creates will
// be wired into Kubernetes' cascading-deletion graph. Deleting this single
// anchor at cleanup time lets k8s' built-in GC reap the rest, which keeps
// shutdown work inside Jenkins' SIGTERM grace window.
let private createAnchor (kube: Kubernetes) (nCfg: NetworkCfg) (namespaceContent: NamespaceContent) : unit =
    let nsStr = nCfg.NamespaceProperty
    let rps = nCfg.missionContext.apiRateLimit
    let name = nCfg.AnchorConfigMapName

    LogInfo "Creating anchor ConfigMap %s" name
    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime rps

    let body =
        V1ConfigMap(metadata = (V1ObjectMeta(name = name, namespaceProperty = nsStr) |> withPartOfLabel))

    let created = kube.CreateNamespacedConfigMap(body = body, namespaceParameter = nsStr)
    namespaceContent.Add(created)

    // controller=false: leave the "controller" slot free for the natural owner
    // (e.g. a StatefulSet owns its own pods as controller). blockOwnerDeletion
    // off: we want the anchor delete to return without waiting on finalizers.
    nCfg.anchorOwnerRef <-
        Some(
            V1OwnerReference(
                apiVersion = "v1",
                kind = "ConfigMap",
                name = name,
                uid = created.Metadata.Uid,
                blockOwnerDeletion = System.Nullable<bool>(false),
                controller = System.Nullable<bool>(false)
            )
        )


// Typically one starts with `ConnectToCluster` above to get a `Kubernetes`
// object, and then calls one of these `Kubernetes` extension methods to
// establish a `StellarFormation` object to run tests against.
type Kubernetes with

    // Creates a minimal formation on which to run Jobs; no StatefulSets,
    // services, ingresses or anything. Sets up TCP tuning daemonsets if enabled in mission context.
    member self.MakeEmptyFormation(nCfg: NetworkCfg) : StellarFormation =
        let namespaceContent = NamespaceContent(self, nCfg.missionContext.apiRateLimit, nCfg.NamespaceProperty)

        createAnchor self nCfg namespaceContent

        let formation =
            new StellarFormation(networkCfg = nCfg, kube = self, statefulSets = [], namespaceContent = namespaceContent)

        formation.MaybeDeployTcpTuningDaemonSet()

        formation


    // Creates a full-featured formation involving a StatefulSet, Service, and
    // Ingress for a given NetworkCfg, then waits for it to be ready.
    member self.MakeFormation(nCfg: NetworkCfg) : StellarFormation =
        let nsStr = nCfg.NamespaceProperty
        let namespaceContent = NamespaceContent(self, nCfg.missionContext.apiRateLimit, nsStr)
        let rps = nCfg.missionContext.apiRateLimit

        createAnchor self nCfg namespaceContent

        try
            let svc = nCfg.ToService()
            LogInfo "Creating Service %s" svc.Metadata.Name
            ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
            namespaceContent.Add(self.CreateNamespacedService(body = svc, namespaceParameter = nsStr))

            for cm in nCfg.ToConfigMaps() do
                LogInfo "Creating ConfigMap %s" cm.Metadata.Name
                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
                namespaceContent.Add(self.CreateNamespacedConfigMap(body = cm, namespaceParameter = nsStr))

            let makeStatefulSet coreSet =
                let sts = nCfg.ToStatefulSet coreSet
                LogInfo "Creating StatefulSet %s" sts.Metadata.Name
                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
                self.CreateNamespacedStatefulSet(body = sts, namespaceParameter = nsStr)

            let statefulSets = List.map makeStatefulSet nCfg.CoreSetList

            for statefulSet in statefulSets do
                namespaceContent.Add(statefulSet)

            if not (List.isEmpty statefulSets) then
                let proxyCfg = nCfg.ToHttpProxyConfigMap()
                LogInfo "Creating HTTP proxy ConfigMap %s" proxyCfg.Metadata.Name
                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
                namespaceContent.Add(self.CreateNamespacedConfigMap(body = proxyCfg, namespaceParameter = nsStr))

                let proxyDep = nCfg.ToHttpProxyDeployment()

                LogInfo
                    "Creating HTTP proxy Deployment %s (%d replicas)"
                    proxyDep.Metadata.Name
                    proxyDep.Spec.Replicas.Value

                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
                namespaceContent.Add(self.CreateNamespacedDeployment(body = proxyDep, namespaceParameter = nsStr))

                let proxySvc = nCfg.ToHttpProxyService()
                LogInfo "Creating HTTP proxy Service %s" proxySvc.Metadata.Name
                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)
                namespaceContent.Add(self.CreateNamespacedService(body = proxySvc, namespaceParameter = nsStr))

                let route = nCfg.ToHttpRoute()
                LogInfo "Creating HTTPRoute %s" route.Metadata.Name
                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)

                self.CreateNamespacedCustomObject(
                    body = route,
                    group = "gateway.networking.k8s.io",
                    version = "v1",
                    namespaceParameter = nsStr,
                    plural = "httproutes"
                )
                |> ignore

                namespaceContent.Add(route)

                // Wait for at least one proxy pod to be ready before the driver
                // routes core HTTP through it, so mission startup doesn't spend
                // its retry budget on 502s. The proxy is pinned to the mission's
                // node pool (e.g. largetests/catchup), so first-ready can take
                // several minutes when karpenter must cold-provision a node and
                // the CNI assign an IP -- hence a generous budget. The overall
                // mission timeout still bounds a genuinely stuck proxy.
                let proxyReadyMaxAttempts = 300 // x 2s ~= 10 min

                let rec waitProxyReady (n: int) =
                    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)

                    let d =
                        self.ReadNamespacedDeployment(name = proxyDep.Metadata.Name, namespaceParameter = nsStr)
                    // Status (and ReadyReplicas within it) is populated asynchronously and may be
                    // null right after creation; treat missing as 0 ready and keep polling.
                    let ready = if isNull d.Status then 0 else d.Status.ReadyReplicas.GetValueOrDefault(0)

                    // Throttle the poll log to ~once a minute (every 30th attempt)
                    // plus the first and terminal ready lines, instead of one line every 2s.
                    if ready >= 1 || n = 1 || n % 30 = 0 then
                        LogInfo
                            "HTTP proxy %s: %d ready (attempt %d/%d)"
                            proxyDep.Metadata.Name
                            ready
                            n
                            proxyReadyMaxAttempts

                    if ready < 1 then
                        if n >= proxyReadyMaxAttempts then
                            failwithf
                                "HTTP proxy %s not ready after %d attempts"
                                proxyDep.Metadata.Name
                                proxyReadyMaxAttempts

                        System.Threading.Thread.Sleep(2000)
                        waitProxyReady (n + 1)

                waitProxyReady 1

                // Best-effort wait for the gateway to mark the HTTPRoute Accepted,
                // closing the window between pod-ready and route-programmed (404s).
                // Non-fatal: if status can't be confirmed we log and proceed, since
                // mission-level retries still cover the residual race.
                let routeAccepted () =
                    let gc = new GenericClient(self, "gateway.networking.k8s.io", "v1", "httproutes")

                    gc.ListNamespacedAsync<HTTPRouteList>(nsStr).GetAwaiter().GetResult().Items
                    |> Seq.tryFind (fun r -> r.Metadata.Name = route.Metadata.Name)
                    |> Option.exists
                        (fun r ->
                            match r.Status with
                            | null -> false
                            | s when isNull s.Parents -> false
                            | s ->
                                s.Parents
                                |> Seq.exists
                                    (fun p ->
                                        not (isNull p.Conditions)
                                        && p.Conditions
                                           |> Seq.exists (fun c -> c.Type = "Accepted" && c.Status = "True")))

                let rec waitRouteAccepted (n: int) =
                    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)

                    let accepted =
                        try
                            routeAccepted ()
                        with ex ->
                            LogWarn "HTTPRoute %s status check failed (proceeding): %s" route.Metadata.Name ex.Message
                            true

                    if accepted then
                        LogInfo "HTTPRoute %s Accepted by gateway" route.Metadata.Name
                    elif n >= 30 then
                        LogWarn
                            "HTTPRoute %s not Accepted after 30 attempts; proceeding (mission retries cover it)"
                            route.Metadata.Name
                    else
                        System.Threading.Thread.Sleep(2000)
                        waitRouteAccepted (n + 1)

                waitRouteAccepted 0

            let formation =
                new StellarFormation(
                    networkCfg = nCfg,
                    kube = self,
                    statefulSets = statefulSets,
                    namespaceContent = namespaceContent
                )

            formation.MaybeDeployTcpTuningDaemonSet()
            formation.WaitForAllReplicasOnAllSetsReady()

            if nCfg.missionContext.exportToPrometheus then
                LogInfo "Core metrics will be exported to prometheus"

                nCfg.MapAllPeers
                    (fun (cs: CoreSet) (i: int) ->
                        let podName = nCfg.PodName cs i
                        let shortName = nCfg.PeerShortName cs i
                        ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)

                        let pod : V1Pod =
                            self.ReadNamespacedPod(
                                name = podName.StringName,
                                namespaceParameter = nCfg.NamespaceProperty
                            )

                        LogInfo "Setting pod %s label short_name = %s" podName.StringName shortName.StringName
                        pod.Metadata.Labels.Add("short_name", shortName.StringName) |> ignore
                        ApiRateLimit.sleepUntilNextRateLimitedApiCallTime (rps)

                        self.ReplaceNamespacedPod(
                            body = pod,
                            name = podName.StringName,
                            namespaceParameter = nCfg.NamespaceProperty
                        ))
                |> ignore


            formation
        with x ->
            if nCfg.missionContext.keepData then
                LogError
                    "Exception while building formation, keeping resources for run '%s' in namespace '%s' for debug"
                    nCfg.Nonce
                    nCfg.NamespaceProperty
            else
                LogError
                    "Exception while building formation, cleaning up resources for run '%s' in namespace '%s'"
                    nCfg.Nonce
                    nCfg.NamespaceProperty

                namespaceContent.Cleanup()

            reraise ()


// Formations are _created_ by calling methods on MissionContexts, and
// various MissionContext.Execute* methods drive formation setup and teardown.
// The methods are extensions that have to be defined after Formation itself,
// so they reside here.
type MissionContext with

    member self.MakeFormation (coreSetList: CoreSet list) (passphrase: NetworkPassphrase option) : StellarFormation =
        let networkCfg = MakeNetworkCfg self coreSetList passphrase
        let formation = self.kube.MakeFormation networkCfg
        formation

    member self.MakeFormationForJob
        (opts: CoreSetOptions option)
        (passphrase: NetworkPassphrase option)
        : StellarFormation =
        let networkCfg = MakeNetworkCfg self [] passphrase
        let networkCfg = { networkCfg with jobCoreSetOptions = opts }
        self.kube.MakeFormation networkCfg

    member self.ExecuteJobs
        (opts: CoreSetOptions option)
        (passphrase: NetworkPassphrase option)
        (run: StellarFormation -> unit)
        =
        use formation = self.MakeFormationForJob opts passphrase

        try
            try
                run formation
            finally
                formation.DumpJobData()
        with x ->
            (if self.keepData then formation.KeepData()
             reraise ())

    member self.ExecuteWithOptionalConsistencyCheck
        (coreSetList: CoreSet list)
        (passphrase: NetworkPassphrase option)
        (checkConsistency: bool)
        (run: StellarFormation -> unit)
        : unit =

        // If benchmark-only mode, run benchmark without creating stellar-core pods
        if self.benchmarkInfrastructureOnly.IsSome
           && self.benchmarkInfrastructureOnly.Value then
            LogInfo "Running benchmark only"
            // Create an empty formation just for the benchmark
            let nCfg = MakeNetworkCfg self coreSetList passphrase
            use formation = self.kube.MakeEmptyFormation nCfg
            formation.RunP2PNetworkBenchmark()
            LogInfo "Network benchmark complete. Exiting without running mission"
            ()
        else
            // Run benchmark first if requested (before creating stellar-core pods)
            if self.benchmarkInfrastructure.IsSome && self.benchmarkInfrastructure.Value then
                LogInfo "Running network benchmark before creating stellar-core pods..."
                let nCfg = MakeNetworkCfg self coreSetList passphrase
                use benchFormation = self.kube.MakeEmptyFormation nCfg
                benchFormation.RunP2PNetworkBenchmark()
                LogInfo "Network benchmark complete. Waiting for system to stabilize..."

                // Give the cluster 20 seconds to clean up and stabilize before spinning
                // up core pods
                System.Threading.Thread.Sleep(20000)
                LogInfo "Now creating stellar-core pods..."

            // Now create stellar-core formation and run the actual tests
            use formation = self.MakeFormation coreSetList passphrase

            try
                try
                    formation.WaitUntilReady()
                    run formation
                    if checkConsistency then formation.CheckNoErrorsAndPairwiseConsistency()
                finally
                    formation.DumpData()
            with x ->
                (if self.keepData then formation.KeepData()
                 reraise ())

    member self.Execute
        (coreSetList: CoreSet list)
        (passphrase: NetworkPassphrase option)
        (run: StellarFormation -> unit)
        : unit =
        self.ExecuteWithOptionalConsistencyCheck coreSetList passphrase true run
