#!/usr/bin/env python3
"""Render and check the Studio k8s package (AGT-5030).

Renders both overlays, the operator's cluster setup and the environment
repository template with the pinned kustomize, validates them with the pinned
kubeconform against the Kubernetes 1.37 and Flux schemas, and checks the
package contracts: images only by digest, every Compose service mapped or
listed in the runbook, nothing cluster-scoped in a Studio overlay, the DEV
caps and the DEV runner roles (AGT-5033). The hosting package has its own class
(AGT-5601): one public entrance, its trust rule and its firewall. Two of its
checks need nft, or helm and the Traefik chart, and say so when they are
skipped; TRAEFIK_CHART names a chart file. K8S_TOOLS names the folder of tools.sh; without it the test runs tools.sh.
YAML is read through the pinned yq, so the host needs no YAML package.
"""

import base64
import ipaddress
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

PACKAGE = Path(__file__).resolve().parents[1]
REPOSITORY = PACKAGE.parents[1]
COMPOSE = REPOSITORY / "deploy/compose/monolith-networked"
RUNBOOK = REPOSITORY / "docs/operations/setup/k3s-install.md"
sys.path.insert(0, str(PACKAGE))

import release_images  # noqa: E402

KUBERNETES_VERSION = "1.37.0"
SCHEMA_LOCATIONS = (
    "https://raw.githubusercontent.com/yannh/kubernetes-json-schema/8f3a9bddccbbf525cf0ec3580f752659011e1fa8/"
    "{{.NormalizedKubernetesVersion}}-standalone{{.StrictSuffix}}/{{.ResourceKind}}{{.KindSuffix}}.json",
    "https://raw.githubusercontent.com/datreeio/CRDs-catalog/d2e317b7e8745be8edec578f8fab731be1a4a345/"
    "{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json",
)
ENVIRONMENT_TEMPLATE = PACKAGE / "flux/environment-repository"
HOSTING = PACKAGE / "hosting"
HOSTING_PLATFORM = HOSTING / "environment-repository/clusters/hosting/platform"
HOSTING_SAMPLE = HOSTING / "lab/sample"
# Where k3s unpacks the charts that it ships. Only root can read it.
K3S_CHARTS = Path("/var/lib/rancher/k3s/server/static/charts")
RENDER_TARGETS = (
    "overlays/dev", "overlays/dev/jobs", "overlays/prod", "cluster/dev", "cluster/prod",
    "flux/environment-repository/clusters/dev/studio", "flux/environment-repository/clusters/prod/studio",
)
DIGEST_REFERENCE = re.compile(r"[a-z0-9]+(?:[._-][a-z0-9]+)*(?:\.[a-z0-9-]+)*(?::[0-9]+)?"
                              r"(?:/[a-z0-9]+(?:[._-][a-z0-9]+)*)+@sha256:[0-9a-f]{64}")
# Kind -> (API group, resource) of every kind a Studio overlay may contain. All are namespaced.
NAMESPACED_KINDS = {
    "ConfigMap": ("", "configmaps"),
    "Service": ("", "services"),
    "ServiceAccount": ("", "serviceaccounts"),
    "PersistentVolumeClaim": ("", "persistentvolumeclaims"),
    "ResourceQuota": ("", "resourcequotas"),
    "Deployment": ("apps", "deployments"),
    "Ingress": ("networking.k8s.io", "ingresses"),
    "NetworkPolicy": ("networking.k8s.io", "networkpolicies"),
    "Role": ("rbac.authorization.k8s.io", "roles"),
    "RoleBinding": ("rbac.authorization.k8s.io", "rolebindings"),
}
# Compose settings of the api service that the cluster does not carry, with the reason.
API_SETTINGS_NOT_CARRIED = {
    "HostedGit__BaseUrl": "the cluster uses external repository remotes; hosted Git provisioning is not installed",
    "HostedGit__KeyFile": "the cluster uses external repository remotes; hosted Git key provisioning is not installed",
    "Preview__BaseDomain": "the cluster package has no configured preview host",
    "Preview__HostId": "the cluster package has no configured preview host",
    "StudioData__Remote": "empty by default; an installation sets it in its overlay",
    "TeamPresentation__Write": "off by default; an installation turns it on in its overlay",
    "ServingGeneration__Requested": "empty by default; an installation sets it in its overlay",
    "QUALITY_DOMAIN": "quality-studio is left out of the cluster (runbook)",
    "RemoteGate__SshHost": "the cluster has no gate host binding yet (runbook, api-runtime-compatibility)",
    "RemoteGate__WorkerPath": "the cluster has no gate host binding yet (runbook, api-runtime-compatibility)",
    "Backup__Target__Host": "installation value of an sftp target",
    "Backup__Target__User": "installation value of an sftp target",
    "Backup__Target__Path": "installation value of an sftp target",
    "Backup__Target__Endpoint": "installation value of an s3 target",
    "Backup__Target__Bucket": "installation value of an s3 target",
    "Backup__Target__Prefix": "installation value of an s3 target",
    "Backup__Target__Directory": "compose.backup-mount.yaml is left out of the cluster (runbook)",
}
API_BACKUP_SOURCES_NOT_CARRIED = ("stack", "caddy-data", "origin-pull", "quality-data", "quality-registry")


def tools():
    folder = os.environ.get("K8S_TOOLS")
    if not folder:
        folder = subprocess.run(["bash", str(PACKAGE / "tests/tools.sh")], check=True,
                                capture_output=True, text=True).stdout.strip()
    return Path(folder)


TOOLS = tools()


def kustomize(path):
    result = subprocess.run([str(TOOLS / "kustomize"), "build", str(path)], capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(f"kustomize build {path} failed: {result.stderr}")
    return result.stdout


def documents(text):
    """The non-empty YAML documents of text, read with the pinned yq."""
    result = subprocess.run([str(TOOLS / "yq"), "eval-all", "--output-format=json", "--indent=0", "[explode(.)]", "-"],
                            input=text, capture_output=True, text=True)
    if result.returncode:
        raise AssertionError(f"yq could not read YAML: {result.stderr}")
    return [document for document in json.loads(result.stdout) if document]


def load(path):
    """The single YAML document of path."""
    [document] = documents(path.read_text())
    return document


def kubeconform(text):
    argv = [str(TOOLS / "kubeconform"), "-strict", "-summary", "-kubernetes-version", KUBERNETES_VERSION]
    for location in SCHEMA_LOCATIONS:
        argv += ["-schema-location", location]
    return subprocess.run(argv + ["-"], input=text, capture_output=True, text=True)


def pod_specs(docs):
    for document in docs:
        if document["kind"] in ("Deployment", "StatefulSet", "DaemonSet", "Job"):
            yield document, document["spec"]["template"]["spec"]


def containers(spec):
    return [*spec.get("initContainers", []), *spec.get("containers", [])]


def image_violations(docs):
    """Every container image that is not a repository@sha256:<64 hex> reference."""
    return [f"{document['kind']}/{document['metadata']['name']}/{container['name']}: {container['image']}"
            for document, spec in pod_specs(docs) for container in containers(spec)
            if not DIGEST_REFERENCE.fullmatch(container.get("image", ""))]


def by_kind(docs, kind):
    return {document["metadata"]["name"]: document for document in docs if document["kind"] == kind}


def config_map(docs, prefix):
    pattern = re.compile(re.escape(prefix) + r"(-[a-z0-9]{10})?")
    matches = [d for name, d in by_kind(docs, "ConfigMap").items() if pattern.fullmatch(name)]
    if len(matches) != 1:
        raise AssertionError(f"expected one ConfigMap {prefix}, found {len(matches)}")
    return matches[0]["data"]


def quantity(value):
    units = {"m": 1e-3, "Ki": 2 ** 10, "Mi": 2 ** 20, "Gi": 2 ** 30, "Ti": 2 ** 40}
    text = str(value)
    for suffix, factor in units.items():
        if text.endswith(suffix):
            return float(text[:-len(suffix)]) * factor
    return float(text)


def overlay_images(environment):
    """Keys of release-images.json whose image the overlay runs: the runner image only in DEV (AGT-5033)."""
    return set(release_images.IMAGES) - ({"runner"} if environment == "prod" else set())


def environment_variables(container):
    return {variable["name"]: variable for variable in container.get("env", [])}


def runbook_left_out():
    """Names in the first column of the runbook table of services left out of the cluster."""
    section = RUNBOOK.read_text().split("## Services left out of the cluster", 1)[1].split("\n## ", 1)[0]
    return set(re.findall(r"(?m)^\| `([^`]+)` \|", section))


class KubernetesPackageTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.rendered = {target: kustomize(PACKAGE / target) for target in RENDER_TARGETS}
        cls.docs = {target: documents(text) for target, text in cls.rendered.items()}
        cls.record = release_images.load(PACKAGE / "release-images.json")

    def overlay(self, environment):
        return self.docs[f"overlays/{environment}"]

    def test_every_rendering_passes_the_schema_check(self):
        for target, text in self.rendered.items():
            with self.subTest(target=target):
                result = kubeconform(text)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertRegex(result.stdout, r"Invalid: 0, Errors: 0, Skipped: 0")

    def test_every_image_is_referenced_by_digest(self):
        for target, docs in self.docs.items():
            with self.subTest(target=target):
                self.assertEqual([], image_violations(docs))
        self.assertEqual(12, sum(len(containers(spec)) for _, spec in pod_specs(self.overlay("dev"))))

    def test_digest_check_rejects_tag_only_references(self):
        def deployment(image):
            return [{"kind": "Deployment", "metadata": {"name": "api"},
                     "spec": {"template": {"spec": {"containers": [{"name": "api", "image": image}]}}}}]

        accepted = "ghcr.io/agent-orc/agent-studio-api@sha256:" + "a" * 64
        self.assertEqual([], image_violations(deployment(accepted)))
        for image in ("ghcr.io/agent-orc/agent-studio-api:v0.9.5", "ghcr.io/agent-orc/agent-studio-api",
                      "ghcr.io/agent-orc/agent-studio-api:latest@sha256:abc", "agent-studio-api@sha256:" + "a" * 64,
                      "ghcr.io/agent-orc/agent-studio-api@sha256:" + "A" * 64):
            with self.subTest(image=image):
                self.assertEqual(1, len(image_violations(deployment(image))))

    def test_a_tag_in_a_manifest_fails_the_rendered_check(self):
        scratch = Path(tempfile.mkdtemp(prefix="k8s-package-"))
        self.addCleanup(shutil.rmtree, scratch)
        copy = scratch / "k8s"
        shutil.copytree(PACKAGE, copy, ignore=shutil.ignore_patterns("tests", "__pycache__"))
        frontend = copy / "base/frontend.yaml"
        text = frontend.read_text()
        tagged = re.sub(r"agent-studio-web@sha256:[0-9a-f]{64}", "agent-studio-web:v0.9.5", text)
        self.assertNotEqual(text, tagged)
        frontend.write_text(tagged)
        violations = image_violations(documents(kustomize(copy / "overlays/dev")))
        self.assertEqual(["Deployment/frontend/frontend: ghcr.io/agent-orc/agent-studio-web:v0.9.5"], violations)

    def test_manifest_digests_are_the_checked_in_release_record(self):
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                expected = {f"{entry['repository']}@{entry['digest']}"
                            for key, entry in self.record["images"].items() if key in overlay_images(environment)}
                used = {container["image"] for _, spec in pod_specs(self.overlay(environment))
                        for container in containers(spec)}
                self.assertEqual(expected, used)

    def test_a_flux_release_replaces_every_image_digest_and_the_package_commit(self):
        record = {"schemaVersion": 1, "release": "v1.2.3", "commit": "c" * 40,
                  "images": {key: {"repository": repository, "digest": "sha256:" + "abcde"[index] * 64}
                             for index, (key, (repository, _)) in enumerate(release_images.IMAGES.items())}}
        scratch = Path(tempfile.mkdtemp(prefix="k8s-flux-"))
        self.addCleanup(shutil.rmtree, scratch)
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                folder = scratch / environment
                shutil.copytree(ENVIRONMENT_TEMPLATE / "clusters" / environment / "studio", folder)
                (folder / "release.env").write_text(release_images.environment_record(record, environment))
                flux = documents(kustomize(folder))
                source = by_kind(flux, "GitRepository")[f"studio-{environment}"]
                applied = by_kind(flux, "Kustomization")[f"studio-{environment}"]
                self.assertEqual({"commit": "c" * 40}, source["spec"]["ref"])
                self.assertEqual("https://github.com/agent-orc/agent-studio.git", source["spec"]["url"])
                self.assertEqual(["/*", "!/deploy/", "/deploy/*", "!/deploy/k8s/"], source["spec"]["ignore"].split())
                self.assertEqual("flux-system", applied["metadata"]["namespace"])
                self.assertEqual("v1.2.3", applied["metadata"]["annotations"]["agent-studio/release"])
                self.assertEqual(f"./deploy/k8s/overlays/{environment}", applied["spec"]["path"])
                self.assertEqual(f"studio-{environment}-applier", applied["spec"]["serviceAccountName"])
                images = applied["spec"]["images"]
                self.assertEqual({(e["repository"], e["digest"]) for e in record["images"].values()},
                                 {(i["name"], i["digest"]) for i in images})
                # What kustomize-controller does with spec.images on the overlay of that commit.
                consumer = scratch / f"{environment}-consumer"
                consumer.mkdir()
                (consumer / "kustomization.yaml").write_text(json.dumps({
                    "apiVersion": "kustomize.config.k8s.io/v1beta1", "kind": "Kustomization",
                    "resources": [os.path.relpath(PACKAGE / "overlays" / environment, consumer)],
                    "images": images}))
                deployed = {c["image"] for _, spec in pod_specs(documents(kustomize(consumer))) for c in containers(spec)}
                self.assertEqual({f"{e['repository']}@{e['digest']}" for key, e in record["images"].items()
                                  if key in overlay_images(environment)}, deployed)

    def test_flux_images_rewrite_the_runner_image_annotation_with_the_container_image(self):
        # kustomize-controller writes spec.images into the overlay's own
        # kustomization.yaml (fluxcd/pkg kustomize generator), so the overlay's
        # image configuration applies to them.
        digest = "sha256:" + "e" * 64
        scratch = Path(tempfile.mkdtemp(prefix="k8s-flux-images-"))
        self.addCleanup(shutil.rmtree, scratch)
        copy = scratch / "k8s"
        shutil.copytree(PACKAGE, copy, ignore=shutil.ignore_patterns("tests", "__pycache__"))
        overlay = copy / "overlays/dev/kustomization.yaml"
        overlay.write_text(overlay.read_text() + f"images:\n  - name: ghcr.io/agent-orc/agent-host\n    digest: {digest}\n")
        runners = {name: d for name, d in by_kind(documents(kustomize(overlay.parent)), "Deployment").items()
                   if name.startswith("runner-")}
        self.assertEqual({"runner-coding", "runner-review"}, set(runners))
        for name, deployment in runners.items():
            with self.subTest(runner=name):
                template = deployment["spec"]["template"]
                images = {c["image"] for c in containers(template["spec"])}
                self.assertEqual({f"ghcr.io/agent-orc/agent-host@{digest}"}, images)
                self.assertEqual(images, {template["metadata"]["annotations"]["agent-studio/runner-image"]})

    def test_environment_folders_and_their_root(self):
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                root = load(ENVIRONMENT_TEMPLATE / "clusters" / environment / "kustomization.yaml")
                self.assertEqual(["flux-system", "studio"], root["resources"])
                kinds = sorted(d["kind"] for d in self.docs[f"flux/environment-repository/clusters/{environment}/studio"])
                self.assertEqual(["ConfigMap", "GitRepository", "Kustomization"], kinds)
        readme = (ENVIRONMENT_TEMPLATE / "README.md").read_text()
        self.assertIn("| `clusters/dev/studio/release.env` | The DEV deploy identity. |", readme)
        self.assertIn("| `clusters/prod/studio/release.env` | Only an approved promotion", readme)

    def test_every_compose_service_maps_to_a_workload_or_the_runbook(self):
        services = set(load(COMPOSE / "compose.yaml")["services"])
        services |= set(load(COMPOSE / "runtime-compatibility.yaml")["services"])
        for overlay in ("compose.runner-host.yaml", "compose.backup-mount.yaml"):
            self.assertLessEqual(set(load(COMPOSE / overlay)["services"]), services)
        left_out = runbook_left_out()
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                mapped = [name for document in self.overlay(environment)
                          for name in document["metadata"].get("annotations", {})
                          .get("agent-studio/compose-services", "").split(",") if name]
                self.assertEqual(len(mapped), len(set(mapped)), "a Compose service maps to two workloads")
                self.assertLessEqual(set(mapped), services, "annotation names an unknown Compose service")
                self.assertEqual(set(), set(mapped) & left_out, "a service is both mapped and left out")
                self.assertEqual(services, set(mapped) | (left_out & services))
        self.assertLessEqual({"compose.runner-host.yaml", "compose.backup-mount.yaml"}, left_out)

    def test_no_studio_object_is_cluster_scoped_or_needs_a_cluster_role(self):
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                for document in self.overlay(environment):
                    self.assertIn(document["kind"], NAMESPACED_KINDS)
                    self.assertEqual(f"studio-{environment}", document["metadata"]["namespace"])
                for binding in by_kind(self.overlay(environment), "RoleBinding").values():
                    self.assertEqual("Role", binding["roleRef"]["kind"])
        for environment in release_images.ENVIRONMENTS:
            cluster = self.docs[f"cluster/{environment}"]
            with self.subTest(cluster=environment):
                self.assertNotIn("ClusterRole", {d["kind"] for d in cluster})
                self.assertNotIn("ClusterRoleBinding", {d["kind"] for d in cluster})
                for binding in by_kind(cluster, "RoleBinding").values():
                    self.assertEqual("Role", binding["roleRef"]["kind"])
                    self.assertEqual(f"studio-{environment}", binding["metadata"]["namespace"])

    def test_delivery_observer_can_only_read_dev_flux_and_pods(self):
        text = (PACKAGE / "controller/observer.yaml").read_text()
        result = kubeconform(text)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        docs = documents(text)
        self.assertEqual({"ServiceAccount", "Role", "RoleBinding"}, {doc["kind"] for doc in docs})
        roles = by_kind(docs, "Role")
        self.assertEqual([{"apiGroups": ["kustomize.toolkit.fluxcd.io"], "resources": ["kustomizations"],
                           "resourceNames": ["flux-system", "studio-dev"], "verbs": ["get"]},
                          {"apiGroups": ["source.toolkit.fluxcd.io"], "resources": ["gitrepositories"],
                           "resourceNames": ["studio-dev"], "verbs": ["get"]}],
                         roles["studio-dev-delivery-flux"]["rules"])
        self.assertEqual("flux-system", roles["studio-dev-delivery-flux"]["metadata"]["namespace"])
        self.assertEqual([{"apiGroups": [""], "resources": ["pods"], "verbs": ["list"]}],
                         roles["studio-dev-delivery-pods"]["rules"])
        self.assertEqual("studio-dev", roles["studio-dev-delivery-pods"]["metadata"]["namespace"])
        for binding in by_kind(docs, "RoleBinding").values():
            self.assertEqual("Role", binding["roleRef"]["kind"])
            self.assertEqual(roles[binding["roleRef"]["name"]]["metadata"]["namespace"], binding["metadata"]["namespace"])
            self.assertEqual([{"kind": "ServiceAccount", "name": "studio-dev-delivery-observer", "namespace": "flux-system"}],
                             binding["subjects"])
        self.assertFalse(by_kind(docs, "ServiceAccount")["studio-dev-delivery-observer"]["automountServiceAccountToken"])

    def test_dev_fixture_rights_and_quota_are_namespace_scoped(self):
        docs = self.docs["overlays/dev/jobs"]
        namespace = by_kind(self.docs["cluster/dev"], "Namespace")["studio-dev-jobs"]
        self.assertEqual("restricted", namespace["metadata"]["labels"]["pod-security.kubernetes.io/enforce"])
        self.assertNotIn("studio-dev-jobs", by_kind(self.docs["cluster/prod"], "Namespace"))
        for document in docs:
            self.assertIn(document["kind"], NAMESPACED_KINDS)
            self.assertEqual("studio-dev-jobs", document["metadata"]["namespace"])
        role = by_kind(docs, "Role")["studio-job-runner"]
        actual = {(group, resource, verb) for rule in role["rules"] for group in rule["apiGroups"]
                  for resource in rule["resources"] for verb in rule["verbs"]}
        expected = ({("batch", "jobs", verb) for verb in ("create", "get", "list", "watch", "delete")}
                    | {("", "pods", verb) for verb in ("get", "list", "watch")}
                    | {("", "pods/log", "get")})
        self.assertEqual(expected, actual)
        binding = by_kind(docs, "RoleBinding")["studio-job-runner"]
        self.assertEqual("Role", binding["roleRef"]["kind"])
        self.assertEqual("studio-job-runner", binding["roleRef"]["name"])
        self.assertEqual([{"kind": "ServiceAccount", "name": "studio-job-runner", "namespace": "studio-dev-jobs"}],
                         binding["subjects"])
        self.assertFalse(by_kind(docs, "ServiceAccount")["studio-job-runner"]["automountServiceAccountToken"])
        quota = by_kind(docs, "ResourceQuota")["studio-dev-fixture-cap"]["spec"]["hard"]
        self.assertEqual("1", quota["count/jobs.batch"])
        self.assertEqual("1", quota["pods"])
        self.assertEqual({"Ingress", "Egress"}, set(by_kind(docs, "NetworkPolicy")["fixture-default-deny"]["spec"]["policyTypes"]))

    def test_the_applier_may_apply_every_kind_and_grant_the_studio_role(self):
        for environment in release_images.ENVIRONMENTS:
            with self.subTest(environment=environment):
                rules = by_kind(self.docs[f"cluster/{environment}"], "Role")["studio-applier"]["rules"]
                self.assertEqual(f"studio-{environment}", by_kind(self.docs[f"cluster/{environment}"], "Role")
                                 ["studio-applier"]["metadata"]["namespace"])

                def allowed(group, resource, verb):
                    return any(group in rule["apiGroups"] and resource in rule["resources"] and verb in rule["verbs"]
                               for rule in rules)

                for kind in {d["kind"] for d in self.overlay(environment)}:
                    group, resource = NAMESPACED_KINDS[kind]
                    for verb in ("get", "list", "watch", "create", "update", "patch", "delete"):
                        self.assertTrue(allowed(group, resource, verb), f"{verb} {resource}")
                for rule in by_kind(self.overlay(environment), "Role")["agent-studio"]["rules"]:
                    for group in rule["apiGroups"]:
                        for resource in rule["resources"]:
                            for verb in rule["verbs"]:
                                self.assertTrue(allowed(group, resource, verb), f"{verb} {resource}")

    def test_pods_meet_the_restricted_pod_security_standard_and_set_resources(self):
        for environment in release_images.ENVIRONMENTS:
            for document, spec in pod_specs(self.overlay(environment)):
                with self.subTest(environment=environment, workload=document["metadata"]["name"]):
                    self.assertTrue(spec["securityContext"]["runAsNonRoot"])
                    self.assertEqual("RuntimeDefault", spec["securityContext"]["seccompProfile"]["type"])
                    self.assertFalse(spec["automountServiceAccountToken"])
                    self.assertEqual("agent-studio", spec["serviceAccountName"])
                    for container in containers(spec):
                        context = container["securityContext"]
                        self.assertFalse(context["allowPrivilegeEscalation"])
                        self.assertTrue(context["readOnlyRootFilesystem"])
                        self.assertEqual(["ALL"], context["capabilities"]["drop"])
                        for side in ("requests", "limits"):
                            self.assertLessEqual({"cpu", "memory"}, set(container["resources"][side]))
                    for volume in spec.get("volumes", []):
                        self.assertTrue({"persistentVolumeClaim", "secret", "configMap", "emptyDir"} & set(volume))

    def test_probes_use_the_existing_health_endpoints(self):
        for environment in release_images.ENVIRONMENTS:
            deployments = by_kind(self.overlay(environment), "Deployment")
            with self.subTest(environment=environment):
                api = deployments["api"]["spec"]["template"]["spec"]["containers"][0]
                for probe in ("startupProbe", "readinessProbe", "livenessProbe"):
                    self.assertIn("http://127.0.0.1:5031/healthz/container", api[probe]["exec"]["command"][-1])
                frontend = deployments["frontend"]["spec"]["template"]["spec"]["containers"][0]
                server = deployments["operations-server"]["spec"]["template"]["spec"]["containers"][0]
                for probe in ("readinessProbe", "livenessProbe"):
                    self.assertEqual({"path": "/", "port": "http"}, frontend[probe]["httpGet"])
                    self.assertEqual({"path": "/healthz", "port": "http"}, server[probe]["httpGet"])
                agent = deployments["operations-agent"]["spec"]["template"]["spec"]["containers"][0]
                self.assertNotIn("readinessProbe", agent)
        self.assertIn("The Operations Agent has no health endpoint", RUNBOOK.read_text())

    def test_overlay_settings(self):
        expected = {"dev": ("studio-dev.kori.internal", 1, "50Gi"), "prod": ("studio-prod.kori.internal", 2, "200Gi")}
        for environment, (host, frontend_replicas, size) in expected.items():
            docs = self.overlay(environment)
            with self.subTest(environment=environment):
                ingress = by_kind(docs, "Ingress")["studio"]
                self.assertEqual("traefik", ingress["spec"]["ingressClassName"])
                self.assertEqual([host], [rule["host"] for rule in ingress["spec"]["rules"]])
                self.assertEqual([{"hosts": [host], "secretName": f"studio-{environment}-tls"}], ingress["spec"]["tls"])
                api_paths = {p["path"]: p["pathType"] for p in ingress["spec"]["rules"][0]["http"]["paths"]
                             if p["backend"]["service"]["name"] == "api"}
                self.assertEqual({"/healthz": "Exact", "/api": "Prefix", "/hubs": "Prefix",
                                  "/.well-known/agent-studio": "Prefix", "/.well-known/openid-configuration": "Exact",
                                  "/jwks.json": "Exact"}, api_paths)
                claim = by_kind(docs, "PersistentVolumeClaim")["studio-data"]["spec"]
                self.assertEqual("local-path", claim["storageClassName"])
                self.assertEqual(size, claim["resources"]["requests"]["storage"])
                deployments = by_kind(docs, "Deployment")
                self.assertEqual("kata", deployments["api"]["spec"]["template"]["spec"]["runtimeClassName"])
                self.assertEqual(1, deployments["api"]["spec"]["replicas"])
                self.assertEqual("Recreate", deployments["api"]["spec"]["strategy"]["type"])
                self.assertEqual(frontend_replicas, deployments["frontend"]["spec"]["replicas"])
                api, frontend = config_map(docs, "studio-api"), config_map(docs, "studio-frontend")
                self.assertEqual((host, host, host), (api["AllowedHosts"], api["STUDIO_DOMAIN"], frontend["STUDIO_DOMAIN"]))
                self.assertEqual(api["Security__TrustedProxyAddresses"], frontend["STUDIO_TRUSTED_PROXIES"])
                for policy in ("api-ingress", "frontend-ingress"):
                    selector = by_kind(docs, "NetworkPolicy")[policy]["spec"]["ingress"][0]["from"][0]
                    self.assertEqual({"kubernetes.io/metadata.name": "traefik"}, selector["namespaceSelector"]["matchLabels"])

    def test_dev_has_the_pilot_cap_and_one_coding_and_one_review_slot(self):
        docs = self.overlay("dev")
        quota = by_kind(docs, "ResourceQuota")["studio-dev-pilot-cap"]["spec"]["hard"]
        self.assertEqual({"requests.cpu": "8", "requests.memory": "16Gi", "limits.cpu": "8", "limits.memory": "16Gi"},
                         quota)
        self.assertEqual({"coding": "1", "review": "1"}, config_map(docs, "studio-execution-slots"))
        self.assertEqual("1", config_map(docs, "studio-api")["ReviewDecisionOrchestrator__MaxParallelReviews"])
        self.assertNotIn("ResourceQuota", {d["kind"] for d in self.overlay("prod")})
        # The limits of every pod, with one extra pod of each rolling workload, fit the quota.
        for side, resource in (("limits", "cpu"), ("limits", "memory"), ("requests", "cpu"), ("requests", "memory")):
            total = 0.0
            for document, spec in pod_specs(docs):
                app = sum(quantity(c["resources"][side][resource]) for c in spec["containers"])
                init = max((quantity(c["resources"][side][resource]) for c in spec.get("initContainers", [])), default=0)
                surge = 1 if document["spec"]["strategy"]["type"] == "RollingUpdate" else 0
                total += max(app, init) * (document["spec"]["replicas"] + surge)
            with self.subTest(quota=f"{side}.{resource}"):
                self.assertLessEqual(total, quantity(quota[f"{side}.{resource}"]))

    def test_dev_runs_one_coding_and_one_review_runner_role_that_roll_without_dropping_work(self):
        docs = self.overlay("dev")
        host = by_kind(docs, "Ingress")["studio"]["spec"]["rules"][0]["host"]
        runners = {name: d for name, d in by_kind(docs, "Deployment").items() if name.startswith("runner-")}
        self.assertEqual({"runner-coding", "runner-review"}, set(runners))
        self.assertEqual(set(), {name for name in by_kind(self.overlay("prod"), "Deployment") if name.startswith("runner-")})
        self.assertEqual("local-path", by_kind(docs, "PersistentVolumeClaim")["runner-state"]["spec"]["storageClassName"])
        for name, deployment in runners.items():
            role = name.removeprefix("runner-")
            with self.subTest(role=role):
                spec = deployment["spec"]
                self.assertEqual(1, spec["replicas"])
                self.assertEqual({"type": "RollingUpdate", "rollingUpdate": {"maxSurge": 1, "maxUnavailable": 0}},
                                 spec["strategy"])
                template = spec["template"]
                pod = template["spec"]
                [runner] = pod["containers"]
                image = runner["image"]
                self.assertTrue(image.startswith("ghcr.io/agent-orc/agent-host@sha256:"))
                self.assertEqual(image, template["metadata"]["annotations"]["agent-studio/runner-image"])
                self.assertEqual("kata", pod["runtimeClassName"])
                env = environment_variables(runner)
                self.assertEqual(role, env["RUNNER_ROLE"]["value"])
                self.assertEqual(f"https://{host}", env["RUNNER_SERVER_URL"]["value"])
                self.assertEqual({"configMapKeyRef": {"name": "studio-execution-slots", "key": role}},
                                 env["RUNNER_MAX_PARALLELISM"]["valueFrom"])
                annotation = {"fieldRef": {"fieldPath": "metadata.annotations['agent-studio/runner-image']"}}
                self.assertEqual(annotation, env["RUNNER_POD_RELEASE_IMAGE"]["valueFrom"])
                self.assertEqual(annotation, env["RUNNER_REVIEW_IMAGE_REF"]["valueFrom"])
                self.assertEqual({"fieldRef": {"fieldPath": "metadata.name"}}, env["RUNNER_POD_NAME"]["valueFrom"])
                self.assertEqual(f"/var/lib/agent-host/{role}/slots", env["RUNNER_POD_SLOTS_DIR"]["value"])
                self.assertEqual("a,b", env["RUNNER_POD_SLOTS"]["value"])
                mounts = {m["mountPath"]: m for m in runner["volumeMounts"]}
                self.assertEqual({"name": "runner-state", "subPath": role, "mountPath": f"/var/lib/agent-host/{role}"},
                                 mounts[f"/var/lib/agent-host/{role}"])
                # The new pod is ready only after it acknowledged its release; the
                # old pod drains in its preStop hook within the grace period.
                self.assertEqual(["dotnet", "/opt/agent-host/agent-host.dll", "pod-ready"],
                                 runner["readinessProbe"]["exec"]["command"])
                self.assertEqual(["dotnet", "/opt/agent-host/agent-host.dll", "pod-drain"],
                                 runner["lifecycle"]["preStop"]["exec"]["command"])
                self.assertGreater(pod["terminationGracePeriodSeconds"], int(env["RUNNER_DRAIN_TIMEOUT_SECONDS"]["value"]))
                self.assertGreaterEqual(quantity(runner["resources"]["limits"]["cpu"]), 2 if role == "review" else 1)
                other = "coding" if role == "review" else "review"
                self.assertEqual("0", env[f"RUNNER_HOST_{other.upper()}_SLOTS"]["value"])

    def test_frontend_caddyfile_equals_the_compose_one_apart_from_the_trusted_proxy(self):
        def body(path):
            return [line for line in path.read_text().splitlines()
                    if not line.strip().startswith("#") and "trusted_proxies static" not in line]

        self.assertEqual(body(COMPOSE / "Caddyfile.frontend"), body(PACKAGE / "base/Caddyfile.frontend"))
        self.assertIn("trusted_proxies static {$STUDIO_TRUSTED_PROXIES}", (PACKAGE / "base/Caddyfile.frontend").read_text())

    def test_api_carries_every_compose_setting_or_names_why_not(self):
        compose = load(COMPOSE / "compose.yaml")["services"]["api"]["environment"]
        docs = self.overlay("dev")
        api = by_kind(docs, "Deployment")["api"]["spec"]["template"]["spec"]["containers"][0]
        carried = set(config_map(docs, "studio-api")) | {variable["name"] for variable in api["env"]}
        missing = {key for key in compose if key not in carried and key not in API_SETTINGS_NOT_CARRIED
                   and not any(key.startswith(f"Backup__Sources__{source}__") for source in API_BACKUP_SOURCES_NOT_CARRIED)}
        self.assertEqual(set(), missing)
        self.assertEqual(set(), set(API_SETTINGS_NOT_CARRIED) - set(compose), "stale exclusion")


def key_paths(value, path=()):
    """Every (path, value) pair of a nested YAML value."""
    children = value.items() if isinstance(value, dict) else enumerate(value) if isinstance(value, list) else ()
    for key, child in children:
        yield (*path, key), child
        yield from key_paths(child, (*path, key))


def traefik_chart():
    named = os.environ.get("TRAEFIK_CHART")
    if named:
        return Path(named)
    try:
        charts = sorted(K3S_CHARTS.glob("traefik-[0-9]*.tgz"))
    except PermissionError:
        return None
    return charts[-1] if charts else None


class TraefikChartTests(unittest.TestCase):
    def test_inaccessible_k3s_folder_leaves_the_chart_unavailable(self):
        with patch.dict(os.environ, TRAEFIK_CHART=""), patch.object(Path, "glob", side_effect=PermissionError):
            self.assertIsNone(traefik_chart())

    def test_explicit_chart_bypasses_k3s_discovery(self):
        with patch.dict(os.environ, TRAEFIK_CHART="custom.tgz"), patch.object(Path, "glob") as discover:
            self.assertEqual(Path("custom.tgz"), traefik_chart())
            discover.assert_not_called()


class HostingPackageTests(unittest.TestCase):
    """The public entrance of the hosted apps (AGT-5601)."""

    @classmethod
    def setUpClass(cls):
        cls.rendered = {folder: kustomize(folder) for folder in (HOSTING_PLATFORM, HOSTING_SAMPLE)}
        cls.platform = documents(cls.rendered[HOSTING_PLATFORM])
        cls.sample = documents(cls.rendered[HOSTING_SAMPLE])
        cls.values_text = by_kind(cls.platform, "HelmChartConfig")["traefik"]["spec"]["valuesContent"]
        [cls.values] = documents(cls.values_text)

    def skip(self, reason):
        print(f"\nSKIPPED {self.id().rsplit('.', 1)[-1]}: {reason}", file=sys.stderr)
        self.skipTest(reason)

    def cloudflare_ranges(self):
        entries = re.findall(r"(?m)^\t(\S+/\d+)", (COMPOSE / "cloudflare-ips.caddy").read_text())
        ranges = [entry for entry in entries if ipaddress.ip_network(entry).version == 4]
        self.assertGreater(len(ranges), 10)
        return ranges

    def test_the_manifests_pass_the_schema_check(self):
        for folder, text in self.rendered.items():
            with self.subTest(folder=folder.name):
                result = kubeconform(text)
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                self.assertRegex(result.stdout, r"Invalid: 0, Errors: 0, Skipped: 0")

    def test_the_traefik_values_open_only_port_443_on_the_labelled_node(self):
        self.assertNotRegex(self.values_text, "LoadBalancer|NodePort")
        self.assertNotIn("type", self.values["service"])
        self.assertEqual("ClusterIP", self.values["service"]["spec"]["type"])
        host_ports = {path: value for path, value in key_paths(self.values) if path[-1] in ("hostPort", "hostNetwork")}
        self.assertEqual({("ports", "websecure", "hostPort"): 443}, host_ports)
        self.assertEqual({"hosting.studio.io/ingress": "true"}, self.values["nodeSelector"])
        self.assertEqual(1, self.values["deployment"]["replicas"])
        self.assertEqual({"maxSurge": 0, "maxUnavailable": 1}, self.values["updateStrategy"]["rollingUpdate"])
        self.assertEqual("delete", self.values["ports"]["websecure"]["http"]["aliasHeadersStrategy"])
        self.assertIs(True, self.values["providers"]["kubernetesCRD"]["enabled"])

    def test_no_manifest_opens_a_node_port(self):
        services = [d for d in self.platform + self.sample if d["kind"] == "Service"]
        self.assertEqual({"ClusterIP"}, {d["spec"].get("type", "ClusterIP") for d in services})
        inside = by_kind(self.platform, "Service")["hosting-ingress"]["spec"]
        self.assertEqual("10.77.0.80", inside["clusterIP"])
        for document, spec in pod_specs(self.sample):
            self.assertEqual([], [path for path, _ in key_paths(spec) if path[-1] in ("hostPort", "hostNetwork")])

    def test_the_entrance_demands_and_verifies_the_client_certificate(self):
        option = by_kind(self.platform, "TLSOption")["default"]
        self.assertEqual({"minVersion": "VersionTLS12",
                          "clientAuth": {"secretNames": ["public-entrance-cloudflare-ca"],
                                         "clientAuthType": "RequireAndVerifyClientCert"}}, option["spec"])
        store = by_kind(self.platform, "TLSStore")["default"]
        self.assertEqual({"defaultCertificate": {"secretName": "public-entrance-certificate"}}, store["spec"])
        # Traefik ignores a default from any other namespace, so an app cannot replace the rule.
        namespace = self.values["providers"]["kubernetesCRD"]["defaultTLSResourcesNamespace"]
        self.assertEqual({namespace}, {option["metadata"]["namespace"], store["metadata"]["namespace"]})

    def test_no_file_contains_a_key_or_certificate(self):
        self.assertEqual([], [d["metadata"]["name"] for d in self.platform + self.sample if d["kind"] == "Secret"])
        marker = "-----BEGIN "
        encoded = base64.b64encode(marker.encode()).decode()[:12]
        for path in sorted(p for p in HOSTING.rglob("*") if p.is_file() and "__pycache__" not in p.parts):
            with self.subTest(path=str(path.relative_to(HOSTING))):
                text = path.read_text()
                self.assertNotIn(marker, text)
                self.assertNotIn(encoded, text)
                self.assertNotRegex(text, r"(?m)^\s*(tls\.key|tls\.crt|ca\.crt|tls\.ca)\s*:")

    def test_the_cloudflare_ranges_match_their_source(self):
        expected = self.cloudflare_ranges()
        self.assertEqual(expected, self.values["ports"]["websecure"]["forwardedHeaders"]["trustedIPs"])
        firewall = (HOSTING / "firewall/hosting.nft.example").read_text()
        [block] = re.findall(r"set cloudflare_ipv4 \{.*?elements = \{(.*?)\}", firewall, re.DOTALL)
        self.assertEqual(expected, re.findall(r"(?m)^\s*([0-9.]+/\d+),$", block))

    def test_the_range_generator_repairs_both_files_and_reports_a_difference(self):
        scratch = Path(tempfile.mkdtemp(prefix="k8s-ranges-"))
        self.addCleanup(shutil.rmtree, scratch)
        hosting = scratch / "deploy/k8s/hosting"
        shutil.copytree(HOSTING, hosting)
        source = scratch / "deploy/compose/monolith-networked/cloudflare-ips.caddy"
        source.parent.mkdir(parents=True)
        source.write_text("trusted_proxies static \\\n\t192.0.2.0/24 \\\n\t198.51.100.0/24 \\\n\t2001:db8::/32\n")

        def generate(*arguments):
            return subprocess.run([sys.executable, "-I", str(hosting / "update-cloudflare-ranges"), *arguments],
                                  capture_output=True, text=True)

        check = generate("--check")
        self.assertEqual(1, check.returncode)
        self.assertIn("ingress.yaml differs", check.stderr)
        self.assertIn("hosting.nft.example differs", check.stderr)
        self.assertEqual(0, generate().returncode)
        self.assertEqual(0, generate("--check").returncode)
        config = by_kind(documents(kustomize(hosting / HOSTING_PLATFORM.relative_to(HOSTING))), "HelmChartConfig")
        [values] = documents(config["traefik"]["spec"]["valuesContent"])
        self.assertEqual(["192.0.2.0/24", "198.51.100.0/24"],
                         values["ports"]["websecure"]["forwardedHeaders"]["trustedIPs"])
        self.assertIn("192.0.2.0/24,\n            198.51.100.0/24,\n            # END",
                      (hosting / "firewall/hosting.nft.example").read_text())

    def test_the_traefik_chart_renders_the_values(self):
        helm = shutil.which("helm")
        archive = traefik_chart()
        if not helm or not archive:
            self.skip("needs helm in PATH and the Traefik chart (TRAEFIK_CHART or the chart folder of k3s)")
        # k3s sets the tag of the Traefik release in its own HelmChart; the chart checks its options against it.
        chart = subprocess.run([helm, "show", "chart", str(archive)], check=True, capture_output=True, text=True)
        [about] = documents(chart.stdout)
        with tempfile.NamedTemporaryFile("w", suffix=".yaml") as values:
            values.write(self.values_text)
            values.flush()
            result = subprocess.run([helm, "template", "traefik", str(archive), "--namespace", "kube-system",
                                     "--set-string", f"image.tag={about['appVersion']}", "--values", values.name],
                                    capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stderr)
        docs = documents(result.stdout)
        self.assertEqual({"ClusterIP"}, {d["spec"]["type"] for d in docs if d["kind"] == "Service"})
        [(deployment, spec)] = pod_specs(docs)
        self.assertEqual({"hosting.studio.io/ingress": "true"}, spec["nodeSelector"])
        self.assertFalse(spec.get("hostNetwork", False))
        self.assertEqual({"type": "RollingUpdate", "rollingUpdate": {"maxSurge": 0, "maxUnavailable": 1}},
                         deployment["spec"]["strategy"])
        [container] = containers(spec)
        self.assertEqual([("websecure", 443)],
                         [(port["name"], port["hostPort"]) for port in container["ports"] if "hostPort" in port])
        arguments = {argument.lower() for argument in container["args"]}
        trusted = ",".join(self.cloudflare_ranges())
        for expected in ("--entrypoints.websecure.http.aliasheadersstrategy=delete",
                         f"--entrypoints.websecure.forwardedheaders.trustedips={trusted}",
                         "--entrypoints.websecure.http.tls=true", "--providers.kubernetescrd",
                         "--providers.kubernetescrd.defaulttlsresourcesnamespace=kube-system"):
            self.assertIn(expected, arguments)

    def test_the_firewall_forwards_only_cloudflare_to_port_443(self):
        text = (HOSTING / "firewall/hosting.nft.example").read_text()
        chains = {name: [line.strip() for line in body.splitlines() if line.strip()]
                  for name, body in re.findall(r"(?ms)^    chain (\w+) \{\n(.*?)^    \}", text)}
        self.assertEqual({"input", "forward"}, set(chains))
        self.assertEqual(["type filter hook forward priority filter; policy accept;",
                          "iifname != $public_interface accept",
                          "ct state established,related accept",
                          "ip saddr @cloudflare_ipv4 meta l4proto tcp ct original proto-dst 443 accept",
                          "drop"], chains["forward"])
        self.assertEqual("drop", chains["input"][-1])
        self.assertNotIn("flush ruleset", text)

    def test_nft_accepts_the_filled_in_firewall(self):
        nft = shutil.which("nft") or shutil.which("nft", path="/usr/sbin:/sbin")
        if not nft:
            self.skip("needs nft")
        text = (HOSTING / "firewall/hosting.nft.example").read_text()
        filled = text.replace("FILL_IN_PUBLIC_INTERFACE", "eth0").replace("FILL_IN_OTHER_NODES", "192.0.2.11, 192.0.2.12")
        self.assertNotIn("FILL_IN_", filled)

        def check(content, *prefix):
            with tempfile.NamedTemporaryFile("w", suffix=".nft") as rules:
                rules.write(content)
                rules.flush()
                return subprocess.run([*prefix, nft, "-c", "-f", rules.name], capture_output=True, text=True, timeout=30)

        # nft reads the rules of the kernel even for a check. A user namespace gives that right without root.
        prefix = []
        result = check(filled)
        if "Operation not permitted" in result.stderr and shutil.which("unshare"):
            prefix = ["unshare", "--map-root-user", "--net"]
            result = check(filled, *prefix)
        if "Operation not permitted" in result.stderr:
            self.skip("nft needs root or a user namespace here")
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertNotEqual(0, check(text, *prefix).returncode, "nft must refuse the file until it is filled in")

    def test_the_samples_bring_their_own_example_names(self):
        [rule] = by_kind(self.sample, "Ingress")["sample-nginx"]["spec"]["rules"]
        self.assertEqual("sample.example.test", rule["host"])
        [route] = by_kind(self.sample, "IngressRoute")["sample-redirect"]["spec"]["routes"]
        self.assertEqual("Host(`go.example.test`)", route["match"])
        self.assertEqual([{"name": "sample-redirect"}], route["middlewares"])
        redirect = by_kind(self.sample, "Middleware")["sample-redirect"]["spec"]["redirectRegex"]
        self.assertEqual({"regex": "^.*$", "replacement": "https://sample.example.test/", "permanent": False}, redirect)

    def test_nothing_sends_a_hosted_app_through_the_caddy_of_the_studio(self):
        self.assertFalse((HOSTING / "edge").exists())
        pattern = re.compile(r"hosted\.caddy|before-hosting|(?:reverse_proxy|upstream)\s+10\.77\.|"
                             r"hosted domains to the existing Caddy|route domains through Caddy|Caddy ingress")
        files = [path for folder in (REPOSITORY / "docs/operations", PACKAGE) for path in folder.rglob("*")
                 if path.suffix in ("", ".md", ".html", ".yaml", ".example") and path.is_file()]
        files.append(REPOSITORY / "docs/start/README.md")
        self.assertGreater(len(files), 100)
        found = [str(path.relative_to(REPOSITORY)) for path in files
                 if pattern.search(path.read_text(errors="replace"))]
        self.assertEqual([], found)


if __name__ == "__main__":
    unittest.main()
