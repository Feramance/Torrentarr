// Configuration IDs use .NET ordinal casing, not JavaScript's Unicode case folding.
export function sameConfigIdentity(left: string, right: string): boolean {
  const ascii = /^[ -~]*$/;
  return (
    left === right ||
    (ascii.test(left) &&
      ascii.test(right) &&
      left.toLowerCase() === right.toLowerCase())
  );
}

export function findConfigIdentity(
  ids: readonly string[],
  target: string,
): string | undefined {
  if (ids.includes(target)) return target;
  const matches = ids.filter((id) => sameConfigIdentity(id, target));
  return matches.length === 1 ? matches[0] : undefined;
}
