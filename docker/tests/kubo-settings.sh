#!/usr/bin/env bash
set -Eeuo pipefail

script_directory="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
test_directory="$(mktemp -d)"
trap 'rm -rf -- "${test_directory}"' EXIT
export TRUTHGATE_KUBO_SETTINGS_PATH="${test_directory}/kubo-settings.json"

# Import the actual pure functions without running appliance initialization,
# requiring a truthgate OS user, invoking Kubo, or touching operator state.
source <(awk '
    /^(normalize_bool|json_setting|setting)\(\)/ { capture=1 }
    capture { print }
    capture && /^}/ { capture=0 }
' "${script_directory}/../kubo-configure.sh")

assert_equal() {
    [[ "$1" == "$2" ]] || {
        printf 'FAIL %s: expected %s, got %s\n' "$3" "$2" "$1" >&2
        exit 1
    }
}

filters=(.serverProfile .ensureSwarmListeners .holePunching .relayClient
    .provide.enabled .provide.sweepEnabled .provide.resumeEnabled .storage.enableGc)

unset TRUTHGATE_KUBO_TEST_OVERRIDE
for json_value in true false null; do
    jq -n --argjson value "${json_value}" '{serverProfile:$value,ensureSwarmListeners:$value,
        holePunching:$value,relayClient:$value,provide:{enabled:$value,sweepEnabled:$value,
        resumeEnabled:$value},storage:{enableGc:$value}}' >"${TRUTHGATE_KUBO_SETTINGS_PATH}"
    expected="${json_value}"
    [[ "${expected}" != null ]] || expected=true
    for filter in "${filters[@]}"; do
        actual="$(normalize_bool "$(setting TRUTHGATE_KUBO_TEST_OVERRIDE "${filter}" true)")"
        assert_equal "${actual}" "${expected}" "${filter}=${json_value}"
        for override in false true; do
            actual="$(TRUTHGATE_KUBO_TEST_OVERRIDE="${override}" setting TRUTHGATE_KUBO_TEST_OVERRIDE "${filter}" true)"
            assert_equal "${actual}" "${override}" "${filter} environment override"
        done
    done
done

printf '{}\n' >"${TRUTHGATE_KUBO_SETTINGS_PATH}"
for filter in "${filters[@]}"; do
    assert_equal "$(setting TRUTHGATE_KUBO_TEST_OVERRIDE "${filter}" true)" true "${filter} missing"
done
printf '{"storage":{"gcWatermark":0}}\n' >"${TRUTHGATE_KUBO_SETTINGS_PATH}"
assert_equal "$(json_setting '.storage.gcWatermark' 90)" 0 'numeric zero'
printf 'PASS: all 8 persisted booleans preserve true/false; null/missing defaults and environment precedence work; zero is preserved.\n'
