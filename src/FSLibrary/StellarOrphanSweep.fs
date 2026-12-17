// Copyright 2026 Stellar Development Foundation and contributors. Licensed
// under the Apache License, Version 2.0. See the COPYING file at the root
// of this distribution or at http://www.apache.org/licenses/LICENSE-2.0

module StellarOrphanSweep

open System
open System.Text.RegularExpressions
open k8s
open k8s.Models

open StellarCoreCfg
open Logging
open ScriptUtils
open GatewayApiModels

// Resources that look this old must belong to a failed prior run — no healthy
// mission runs anywhere near this long, and the Jenkins lock serializes CI
// jobs, so anything older than this threshold is presumed orphaned.
let defaultMaxAgeDays = 2

let private isOlderThan (cutoff: DateTime) (meta: V1ObjectMeta) : bool =
    meta.CreationTimestamp.HasValue && meta.CreationTimestamp.Value < cutoff

// Only objects supercluster created carry this label. Anything else in the
// namespace (another tool's Deployments, Services, ConfigMaps...) is left alone.
let private isOurs (meta: V1ObjectMeta) : bool =
    not (isNull meta.Labels)
    && meta.Labels.ContainsKey CfgVal.partOfLabelKey
    && meta.Labels.[CfgVal.partOfLabelKey] = CfgVal.partOfLabelValue

let private sweepKind
    (apiRateLimit: int)
    (kind: string)
    (list: unit -> seq<V1ObjectMeta>)
    (delete: string -> unit)
    (cutoff: DateTime)
    : unit =
    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime apiRateLimit

    // Guard the list() itself: on a cluster missing this kind's CRD (e.g. no
    // gateway-api) it throws, and without this catch it would abort the whole
    // sweep and skip the remaining kinds.
    let items =
        try
            list ()
        with ex ->
            LogWarn "Orphan sweep: failed to list %s (skipping kind): %s" kind ex.Message
            Seq.empty

    for meta in items do
        if isOurs meta && isOlderThan cutoff meta then
            try
                LogInfo
                    "Orphan sweep: deleting %s/%s (created %s)"
                    kind
                    meta.Name
                    (meta.CreationTimestamp.Value.ToString("o"))

                ApiRateLimit.sleepUntilNextRateLimitedApiCallTime apiRateLimit
                delete meta.Name
            with ex -> LogWarn "Orphan sweep: failed to delete %s/%s: %s" kind meta.Name ex.Message

// Delete resources older than `cutoff` in the given namespace. Targets the same
// resource type set the retired `clean` verb did (Service, ConfigMap,
// StatefulSet, Ingress, Job, DaemonSet, Deployment) plus ownerless Pods, but
// only objects with supercluster's part-of label. It also helm-uninstalls any
// `parallel-catchup-*` releases (PCv2) so helm's release secrets get tidied
// along with the workloads.
//
// Used by both the automatic on-startup orphan sweep (cutoff = now - 2 days)
// and the explicit `force-clean-namespace` verb (cutoff = DateTime.MaxValue,
// i.e. everything supercluster created).
let private sweepWithCutoff (cutoff: DateTime) (kube: Kubernetes) (ns: string) (apiRateLimit: int) : unit =
    LogInfo "Orphan sweep starting: namespace=%s cutoff=%s" ns (cutoff.ToString("o"))

    // 1. helm-uninstall PCv2 releases whose worker pod is older than the cutoff.
    //    Done before the kubectl-style deletes so helm's release secrets get
    //    cleaned up properly, rather than left dangling pointing at deleted
    //    resources.
    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime apiRateLimit

    let stsItems = kube.ListNamespacedStatefulSet(namespaceParameter = ns).Items
    ApiRateLimit.sleepUntilNextRateLimitedApiCallTime apiRateLimit
    let podItems = kube.ListNamespacedPod(namespaceParameter = ns).Items

    for release in podItems
                   |> Seq.filter (fun pod -> isOlderThan cutoff pod.Metadata)
                   |> Seq.map (fun pod -> pod.Metadata.Name)
                   |> Seq.filter
                       (fun name ->
                           name.StartsWith("parallel-catchup-")
                           && Regex.IsMatch(name, "-stellar-core-\\d+$"))
                   |> Seq.map (fun name -> name.Substring(0, name.LastIndexOf("-stellar-core-")))
                   |> Set.ofSeq do
        LogInfo "Orphan sweep: helm uninstall %s" release

        RunShellCommand [| "helm"
                           "uninstall"
                           release
                           "-n"
                           ns |]
        |> ignore

    // 2. Delete the same resource type set the retired `clean` verb targeted.
    //    The order matches the old NamespaceContent.Cleanup so dependent
    //    resources (e.g. service before statefulset) are removed in a sensible
    //    sequence, but k8s GC handles correctness either way.
    sweepKind
        apiRateLimit
        "Service"
        (fun () ->
            kube.ListNamespacedService(namespaceParameter = ns).Items
            |> Seq.map (fun s -> s.Metadata))
        (fun n ->
            kube.DeleteNamespacedService(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "StatefulSet"
        (fun () -> stsItems |> Seq.map (fun s -> s.Metadata))
        (fun n ->
            kube.DeleteNamespacedStatefulSet(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    // PCv2 workers are bare pods, so nothing else in this sweep would reap them.
    // Restricted to ownerless pods: everything else goes away with its controller.
    // Listed here, after the helm uninstalls above, so pods they already removed are not deleted again.
    sweepKind
        apiRateLimit
        "Pod"
        (fun () ->
            kube.ListNamespacedPod(namespaceParameter = ns).Items
            |> Seq.filter (fun p -> isNull p.Metadata.OwnerReferences || p.Metadata.OwnerReferences.Count = 0)
            |> Seq.map (fun p -> p.Metadata))
        (fun n -> kube.DeleteNamespacedPod(namespaceParameter = ns, name = n) |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "Deployment"
        (fun () ->
            kube.ListNamespacedDeployment(namespaceParameter = ns).Items
            |> Seq.map (fun d -> d.Metadata))
        (fun n ->
            kube.DeleteNamespacedDeployment(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "ConfigMap"
        (fun () ->
            kube.ListNamespacedConfigMap(namespaceParameter = ns).Items
            |> Seq.map (fun c -> c.Metadata))
        (fun n ->
            kube.DeleteNamespacedConfigMap(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "Ingress"
        (fun () ->
            kube.ListNamespacedIngress(namespaceParameter = ns).Items
            |> Seq.map (fun i -> i.Metadata))
        (fun n ->
            kube.DeleteNamespacedIngress(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "HTTPRoute"
        (fun () ->
            let gc = new GenericClient(kube, "gateway.networking.k8s.io", "v1", "httproutes")

            gc.ListNamespacedAsync<HTTPRouteList>(ns).GetAwaiter().GetResult().Items
            |> Seq.map (fun r -> r.Metadata))
        (fun n ->
            kube.DeleteNamespacedCustomObject(
                group = "gateway.networking.k8s.io",
                version = "v1",
                namespaceParameter = ns,
                plural = "httproutes",
                name = n,
                propagationPolicy = "Foreground"
            )
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "Job"
        (fun () ->
            kube.ListNamespacedJob(namespaceParameter = ns).Items
            |> Seq.map (fun j -> j.Metadata))
        (fun n ->
            kube.DeleteNamespacedJob(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    sweepKind
        apiRateLimit
        "DaemonSet"
        (fun () ->
            kube.ListNamespacedDaemonSet(namespaceParameter = ns).Items
            |> Seq.map (fun d -> d.Metadata))
        (fun n ->
            kube.DeleteNamespacedDaemonSet(namespaceParameter = ns, name = n, propagationPolicy = "Foreground")
            |> ignore)
        cutoff

    LogInfo "Orphan sweep complete"

// Age-filtered sweep: reap resources older than `maxAgeDays`.
//
// This is a best-effort backstop for the rare cases where a mission's normal
// cleanup didn't run (SIGKILL, OOM-kill, runner power loss, mid-Dispose
// crash). The age threshold needs to be greater than the longest realistic
// mission runtime so an in-flight run is never reaped. PCv2 (the longest
// mission) is expected to finish in under a day; 2 days leaves comfortable
// margin.
let sweep (kube: Kubernetes) (ns: string) (apiRateLimit: int) (maxAgeDays: int) : unit =
    let cutoff = DateTime.UtcNow.AddDays(-(float maxAgeDays))
    sweepWithCutoff cutoff kube ns apiRateLimit

// Unconditional wipe: delete everything supercluster created in the namespace,
// regardless of age. Equivalent to the retired `clean`
// verb. Exposed via the `force-clean-namespace` CLI verb for explicit recovery
// when ops want to reset a namespace without waiting for the next mission run.
let forceCleanNamespace (kube: Kubernetes) (ns: string) (apiRateLimit: int) : unit =
    sweepWithCutoff DateTime.MaxValue kube ns apiRateLimit
