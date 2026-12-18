import { readdirSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import { runInNewContext } from "node:vm";
import { describe, expect, it } from "vitest";

interface PackageManifest {
  devDependencies: Record<string, string>;
  engines: Record<string, string>;
}

interface PackageLock {
  packages: Record<
    string,
    {
      devDependencies?: Record<string, string>;
      engines?: Record<string, string>;
      version?: string;
    }
  >;
}

const packageManifest = JSON.parse(
  readFileSync(resolve(process.cwd(), "package.json"), "utf8"),
) as PackageManifest;
const packageLock = JSON.parse(
  readFileSync(resolve(process.cwd(), "package-lock.json"), "utf8"),
) as PackageLock;
const repositoryRoot = resolve(process.cwd(), "..");

function readRepositoryFile(path: string): string {
  return readFileSync(resolve(repositoryRoot, path), "utf8");
}

interface SemanticVersion {
  major: number;
  minor: number;
  patch: number;
}

interface VersionInterval {
  minimum: SemanticVersion;
  maximum?: SemanticVersion;
}

function compareVersions(
  left: SemanticVersion,
  right: SemanticVersion,
): number {
  return (
    left.major - right.major ||
    left.minor - right.minor ||
    left.patch - right.patch
  );
}

function parseVersion(version: string): SemanticVersion {
  const match = version.match(/^(\d+)(?:\.(\d+))?(?:\.(\d+))?$/);
  if (!match) {
    throw new Error(`Unsupported semantic version: ${version}`);
  }

  return {
    major: Number(match[1]),
    minor: Number(match[2] ?? 0),
    patch: Number(match[3] ?? 0),
  };
}

function parseNodeRange(engineRange: string): VersionInterval[] {
  const intervals = engineRange.split("||").map((alternative) => {
    const match = alternative.trim().match(/^(\^|>=)\s*v?(\d+(?:\.\d+){0,2})$/);
    if (!match) {
      throw new Error(`Unsupported Node engine range: ${engineRange}`);
    }

    const minimum = parseVersion(match[2]);
    return {
      minimum,
      maximum:
        match[1] === "^"
          ? { major: minimum.major + 1, minor: 0, patch: 0 }
          : undefined,
    };
  });

  return intervals.sort((left, right) =>
    compareVersions(left.minimum, right.minimum),
  );
}

function isNodeRangeSubset(
  candidateRange: string,
  supportedRange: string,
): boolean {
  const candidateIntervals = parseNodeRange(candidateRange);
  const supportedIntervals = parseNodeRange(supportedRange);

  return candidateIntervals.every((candidate) =>
    supportedIntervals.some(
      (supported) =>
        compareVersions(supported.minimum, candidate.minimum) <= 0 &&
        (supported.maximum === undefined ||
          (candidate.maximum !== undefined &&
            compareVersions(supported.maximum, candidate.maximum) >= 0)),
    ),
  );
}

function isNodeVersionSupported(
  version: string,
  supportedRange: string,
): boolean {
  const candidate = parseVersion(version);

  return parseNodeRange(supportedRange).some(
    (supported) =>
      compareVersions(supported.minimum, candidate) <= 0 &&
      (supported.maximum === undefined ||
        compareVersions(candidate, supported.maximum) < 0),
  );
}

function majorVersion(versionRange: string): number {
  const match = versionRange.match(/\d+/);
  if (!match) {
    throw new Error(`Unsupported version range: ${versionRange}`);
  }

  return Number(match[0]);
}

describe("development dependency compatibility", () => {
  it("keeps jest-dom compatible with the supported Node version", () => {
    const dependencyName = "@testing-library/jest-dom";
    const lockedDependency =
      packageLock.packages[`node_modules/${dependencyName}`];
    const projectNodeEngine = packageManifest.engines.node;
    const dependencyNodeEngine = lockedDependency.engines?.node;

    expect(packageLock.packages[""].devDependencies?.[dependencyName]).toBe(
      packageManifest.devDependencies[dependencyName],
    );
    expect(
      majorVersion(packageManifest.devDependencies[dependencyName]),
    ).toBeGreaterThanOrEqual(7);
    expect(majorVersion(lockedDependency.version!)).toBeGreaterThanOrEqual(7);
    expect(dependencyNodeEngine).toBeDefined();
    expect(isNodeRangeSubset(projectNodeEngine, dependencyNodeEngine!)).toBe(
      true,
    );
  });

  it("advertises only Node versions supported by direct development dependencies", () => {
    const projectNodeEngine = packageManifest.engines.node;

    for (const dependencyName of Object.keys(packageManifest.devDependencies)) {
      const dependencyNodeEngine =
        packageLock.packages[`node_modules/${dependencyName}`].engines?.node;
      if (!dependencyNodeEngine) {
        continue;
      }

      expect(
        isNodeRangeSubset(projectNodeEngine, dependencyNodeEngine),
        `${dependencyName} must support the complete project Node range`,
      ).toBe(true);
    }
  });

  it("runs CI workflows on a compatible Node version", () => {
    const workflowsDirectory = resolve(repositoryRoot, ".github/workflows");
    for (const workflowName of readdirSync(workflowsDirectory)) {
      const workflow = readFileSync(
        resolve(workflowsDirectory, workflowName),
        "utf8",
      );
      if (!workflow.includes("actions/setup-node@")) {
        continue;
      }

      const configuredNodeVersions = [
        ...workflow.matchAll(
          /\bnode-version:\s*(?:\[\s*)?["']?(\d+(?:\.\d+){0,2})/g,
        ),
      ].map((match) => match[1]);

      expect(
        configuredNodeVersions,
        `${workflowName} must declare a concrete Node version`,
      ).not.toHaveLength(0);
      for (const configuredNodeVersion of configuredNodeVersions) {
        expect(
          isNodeVersionSupported(
            configuredNodeVersion,
            packageManifest.engines.node,
          ),
          `${workflowName} configures Node ${configuredNodeVersion}, which must satisfy ${packageManifest.engines.node}`,
        ).toBe(true);
      }
    }
  });
});

describe("supported Node prerequisites", () => {
  const supportedRangeDescription = "Node.js 22.22.2+ (22.x), 24.15+, or 26+";
  const buildScripts = ["build.sh", "build.bat"];

  it.each(buildScripts)(
    "%s rejects Node versions outside the package engine range",
    (scriptName) => {
      const script = readRepositoryFile(scriptName);
      const versionCheck = script.match(
        /node -e "([^"]*process\.versions\.node[^"]*)"/,
      );

      expect(
        versionCheck,
        `${scriptName} must validate the Node version`,
      ).not.toBeNull();
      const install = /^(?:[ \t]*call )?[ \t]*npm ci[ \t]*$/m.exec(script);
      expect(
        install,
        `${scriptName} must install cleanly from the lockfile`,
      ).not.toBeNull();
      expect(versionCheck!.index).toBeLessThan(install!.index);
      expect(script).not.toMatch(/\bnpm install\b|node_modules/);
      for (const version of [
        "20.0.0",
        "22.22.1",
        "22.22.2",
        "23.99.0",
        "24.14.9",
        "24.15.0",
        "25.0.0",
        "26.0.0",
      ]) {
        const exits: number[] = [];
        runInNewContext(versionCheck![1], {
          process: {
            versions: { node: version },
            exit: (code: number) => exits.push(code),
          },
        });
        expect(exits, `${scriptName} with Node ${version}`).toEqual([
          isNodeVersionSupported(version, packageManifest.engines.node) ? 0 : 1,
        ]);
      }
      expect(script.replaceAll("^(", "(").replaceAll("^)", ")")).toContain(
        supportedRangeDescription,
      );
      expect(script).not.toMatch(/Node\.js 18/);
    },
  );

  it.each(["CONTRIBUTING.md", "docs/development/index.md"])(
    "%s documents the package engine range",
    (documentationPath) => {
      const documentation = readRepositoryFile(documentationPath);

      expect(documentation).toContain(supportedRangeDescription);
      expect(documentation).not.toMatch(/Node\.js 18\+/);
    },
  );
});
