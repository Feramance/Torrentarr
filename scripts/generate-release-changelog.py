import os
import subprocess
from datetime import datetime
import re

repository = os.environ['GITHUB_REPOSITORY']
version = os.environ['VERSION']
tag = f"v{version}"

def categorize_commit(message):
    msg_lower = message.lower()
    if any(x in message for x in ['[minor]', '[major]', 'feat:', 'feature:']):
        return 'Features'
    if 'Add ' in message or 'Implement ' in message:
        return 'Features'
    if any(x in message for x in ['[build]', 'dependabot']):
        return 'Maintenance'
    if any(x in message for x in ['[patch]', 'fix:', 'Fix ', 'Fixed ', 'Hotfix']):
        return 'Bug Fixes'
    if any(x in msg_lower for x in ['docs:', 'doc:', 'document ']):
        return 'Documentation'
    if 'refactor:' in msg_lower or 'Refactor' in message:
        return 'Refactoring'
    if any(x in msg_lower for x in ['perf:', 'performance:', 'optimize:']):
        return 'Performance'
    if any(x in message for x in ['chore:', 'build:', 'ci:', 'Bump ', 'Update ', 'Merge ']):
        return 'Maintenance'
    if message.startswith('Fix '):
        return 'Bug Fixes'
    return 'Maintenance'

previous = subprocess.run(
    ["git", "describe", "--tags", "--abbrev=0", "HEAD^"],
    capture_output=True, text=True,
)
revision_range = [f"{previous.stdout.strip()}..HEAD"] if previous.returncode == 0 else ["HEAD"]
result = subprocess.run(
    ["git", "log", *revision_range, "--format=%H %s", "--no-merges"],
    capture_output=True, text=True,
)

result.check_returncode()
commits = [line for line in result.stdout.strip().split('\n')
           if line and '[skip ci]' not in line and '[ci skip]' not in line and ' chore(release):' not in line]

with open('CHANGELOG.md', 'r', encoding='utf-8') as f:
    content = f.read()

date_str = datetime.now().strftime('%Y-%m-%d')
header = f"## v{version} ({date_str})\n"

if not re.search(rf'^## v{re.escape(version)} \(', content, re.M):
    grouped = {}
    for commit in commits:
        if not commit.strip():
            continue
        try:
            hash_val, msg = commit.split(' ', 1)
            category = categorize_commit(msg)
            if category not in grouped:
                grouped[category] = []
            grouped[category].append(f"- {msg} ([{hash_val[:7]}](https://github.com/{repository}/commit/{hash_val}))")
        except ValueError:
            continue

    entry = header
    group_order = ['Features', 'Bug Fixes', 'Documentation', 'Refactoring', 'Performance', 'Maintenance']
    for group in group_order:
        if group in grouped:
            entry += f"\n### {group}\n"
            for commit_line in grouped[group]:
                entry += f"{commit_line}\n"

    entry += "\n---\n\n"

    changelog_start = content.find("# Changelog\n\n")
    if changelog_start >= 0:
        insert_pos = changelog_start + len("# Changelog\n\n")
        new_content = content[:insert_pos] + entry + content[insert_pos:]
        with open('CHANGELOG.md', 'w', encoding='utf-8') as f:
            f.write(new_content)
        print(f"Generated changelog for v{version}")
