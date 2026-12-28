import type { ContractLock, PackageArtifact } from "./rpc-contract-lock";

export function selectionIntent(lock: ContractLock, id: string): string {
  const details = [...lock.providerImports.values()].filter(value => value.packageId === id)
    .map(value => `implement ${value.contractId} as ${value.key} (${value.presence})`);
  const consumer = lock.packageImports.get(id);
  if (consumer) {
    const grants = consumer.selectedContracts
      ? [...consumer.selectedContracts].map(([key, actions]) => `${key}:${actions.join("+")}`).join(", ")
      : "all public package contracts and applicable actions";
    details.push(`${consumer.presence} ${consumer.localName} [${consumer.consumerRoles.join(",")}]: ${grants}`);
    if (consumer.requiredContracts.length) details.push(`required: ${consumer.requiredContracts.join(",")}`);
  } else details.push("no package API consumer grants");
  return details.join("; ");
}

function pin(value: PackageArtifact | undefined): string {
  return value ? `${value.selectedPackageVersion} ${value.selectedPackageContentIdentity} (${value.registryOrigin ?? "local"}, ${value.requestedVersionRange}, prerelease=${value.includePrerelease})` : "absent";
}

export function* selectionChanges(before: ContractLock, after: ContractLock): Iterable<string> {
  yield `Lock SHA-256: ${before.sha256} -> ${after.sha256}`;
  for (const id of [...new Set([...before.packageArtifacts.keys(), ...after.packageArtifacts.keys()])].sort()) {
    const old = before.packageArtifacts.get(id), next = after.packageArtifacts.get(id);
    if (pin(old) !== pin(next)) yield `${id} artifact: ${pin(old)} -> ${pin(next)}`;
    const from = selectionIntent(before, id), to = selectionIntent(after, id);
    if (from !== to) yield `${id} intent: ${from} -> ${to}`;
    if (!old || !next) continue;
    const changed = [...new Set([...old.contracts.keys(), ...next.contracts.keys()])].filter(key => {
      const a = old.contracts.get(key), b = next.contracts.get(key);
      return !a || !b || a.contractVersion !== b.contractVersion || a.descriptorSha256 !== b.descriptorSha256
        || a.abiSha256 !== b.abiSha256 || a.authorityId !== b.authorityId || a.authorityKind !== b.authorityKind;
    }).sort();
    if (changed.length) yield `${id} changed public contracts: ${changed.join(", ")}`;
    else if (old.selectedPackageContentIdentity !== next.selectedPackageContentIdentity)
      yield `${id} artifact changed; public descriptors and ABI unchanged; selection intent ${from === to ? "unchanged" : "changed"}.`;
    if (old.modelProjectionSha256 !== next.modelProjectionSha256)
      yield `${id} model projection: ${old.modelProjectionSha256} -> ${next.modelProjectionSha256}`;
  }
  for (const key of [...new Set([...before.platformImports.keys(), ...after.platformImports.keys()])].sort()) {
    const describe = (lock: ContractLock) => {
      const value = lock.platformImports.get(key);
      return value ? `${value.contractId} ${value.selectedAuthorityRelease} ${value.selectedAuthorityContentIdentity} (${value.registryOrigin ?? "local"}, ${value.authorityReleaseRange})` : "absent";
    };
    if (describe(before) !== describe(after)) yield `Platform ${key}: ${describe(before)} -> ${describe(after)}`;
  }
}
