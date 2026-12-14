interface FormatMatch {
  hasFile: boolean;
  score?: number | null;
  names?: readonly string[] | null;
}

function FormatNames({ names }: Pick<FormatMatch, "names">) {
  if (!names) return "Unavailable";
  if (names.length === 0) return "None matched";
  return (
    <span className="arr-format-names">
      {names.map((name) => (
        <span className="badge" key={name}>
          {name}
        </span>
      ))}
    </span>
  );
}

export function ArrCustomFormatFields({
  hasFile,
  score,
  names,
  minimum,
}: FormatMatch & { minimum?: number | null }) {
  return (
    <>
      <dt>Minimum custom format score</dt>
      <dd>{minimum ?? "—"}</dd>
      <dt>Custom format score</dt>
      <dd>{hasFile ? score ?? "Unavailable" : "No file"}</dd>
      {hasFile && (
        <>
          <dt>Matched formats</dt>
          <dd>
            <FormatNames names={names} />
          </dd>
        </>
      )}
    </>
  );
}

export function ArrCustomFormatCell({ hasFile, score, names }: FormatMatch) {
  if (!hasFile) return "No file";
  return (
    <div className="arr-format-cell">
      <span>Score {score ?? "unavailable"}</span>
      <FormatNames names={names} />
    </div>
  );
}
