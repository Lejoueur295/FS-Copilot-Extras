#!/usr/bin/env bash
# Runs the tests. Some of them time real network traffic, which a busy build machine can delay: what fails is run once
# more by itself. A test that fails twice fails the build, and its name is shown on the build's page.
project=tests/FsCopilot.Tests/FsCopilot.Tests.csproj
failed() {
  python - "$1" <<'PY'
import sys, xml.etree.ElementTree as X
t = X.parse(sys.argv[1]).getroot(); n = t.tag.split('}')[0] + '}'
where = {u.get('id'): u.find(n + 'TestMethod').get('className') + '.' + u.find(n + 'TestMethod').get('name') for u in t.iter(n + 'UnitTest')}
print('\n'.join(sorted({where[r.get('testId')] for r in t.iter(n + 'UnitTestResult') if r.get('outcome') == 'Failed'})))
PY
}
dotnet test "$project" -c Release --logger "trx;LogFileName=first.trx" --results-directory testresults && exit 0
[ -f testresults/first.trx ] || exit 1            # it didn't even build
names=$(failed testresults/first.trx | tr -d '\r'); [ -n "$names" ] || exit 1
while read -r n; do echo "::warning::Failed the first time: $n"; done <<< "$names"
dotnet test "$project" -c Release --no-build --logger "trx;LogFileName=second.trx" --results-directory testresults \
  --filter "$(sed 's/^/FullyQualifiedName=/' <<< "$names" | paste -sd'|')" && exit 0
while read -r n; do echo "::error::Failed twice: $n"; done <<< "$(failed testresults/second.trx | tr -d '\r')"
exit 1
