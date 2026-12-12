#!/usr/bin/env bash
set -euo pipefail

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)
cd "$root"
fixture=$(mktemp -d)
network_holder=
origin=
proxy=
cleanup() {
    for container in "$proxy" "$origin" "$network_holder"; do
        if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
    done
    rm -rf -- "$fixture"
}
trap cleanup EXIT
if docker compose -f compose.yaml config --services | grep -qx hybrid-admin; then
    echo 'The pilot must be absent from the stock Compose file.' >&2
    exit 1
fi

export TRUTHGATE_PILOT_HOST=admin.fixture.test
export TRUTHGATE_PILOT_CERT_DIR=$fixture
compose=(docker compose -f compose.yaml -f compose.hybrid-admin.yaml)
model=$("${compose[@]}" config --format json)
image=$(jq -er '.services["hybrid-admin"].image' <<< "$model")
restart=$(jq -er '.services["hybrid-admin"].restart' <<< "$model")
jq -e '
    .services as $services
    | $services["hybrid-admin"].restart == "unless-stopped"
      and $services["hybrid-admin"].restart == $services.truthgate.restart
      and $services["hybrid-admin"].depends_on.truthgate.restart
      and ([$services.truthgate.ports[] | select(.target == 8443 and .host_ip == "127.0.0.1")] | length == 1)
' <<< "$model" >/dev/null

umask 077
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=PilotFixtureRoot \
    -keyout "$fixture/ca.key" -out "$fixture/origin-ca.pem" 2>/dev/null
for name in admin.fixture.test wrong.fixture.test; do
    openssl req -new -newkey rsa:2048 -nodes -subj "/CN=$name" \
        -keyout "$fixture/$name.key" -out "$fixture/$name.csr" 2>/dev/null
    printf 'subjectAltName=DNS:%s\nextendedKeyUsage=serverAuth\n' "$name" > "$fixture/$name.ext"
    openssl x509 -req -days 1 -in "$fixture/$name.csr" -CA "$fixture/origin-ca.pem" \
        -CAkey "$fixture/ca.key" -CAcreateserial -extfile "$fixture/$name.ext" \
        -out "$fixture/$name.crt" 2>/dev/null
done
cat "$fixture/admin.fixture.test.crt" "$fixture/admin.fixture.test.key" > "$fixture/edge.pem"

network_holder=$(docker run -d --network none --entrypoint sleep "$image" 300)
run=(docker run --network "container:$network_holder" --user "$(id -u):$(id -g)" -v "$fixture:/certs:ro")
serve_origin() {
    origin=$("${run[@]}" -d --entrypoint openssl "$image" s_server -accept 127.0.0.1:443 \
        -cert "/certs/$1.crt" -key "/certs/$1.key" -tls1_3 -www -quiet)
}
request() {
    local port=$1 server_name=$2 group=$3 host=$4
    printf 'GET / HTTP/1.1\r\nHost: %s\r\nConnection: close\r\n\r\n' "$host" |
        "${run[@]}" --rm -i --entrypoint timeout "$image" 4 openssl s_client -connect "127.0.0.1:$port" \
            -servername "$server_name" -verify_hostname "$server_name" \
            -CAfile /certs/origin-ca.pem -verify_return_error -tls1_3 -groups "$group" -brief -ign_eof
}
probe() {
    request 8443 "$TRUTHGATE_PILOT_HOST" "$1" "$2"
}
wait_for_trusted_http() {
    local port=$1 name=$2 log=$3
    for attempt in $(seq 1 10); do
        if request "$port" "$name" X25519MLKEM768 "$name" > "$log" 2>&1 &&
            grep -q 'Verification: OK' "$log" && grep -Eq 'HTTP/1.[01] 200' "$log"; then
            return 0
        fi
        sleep .2
    done
    echo "No trusted HTTP response from $name on port $port" >&2
    head -30 "$log" >&2
    return 1
}

serve_origin "$TRUTHGATE_PILOT_HOST"
wait_for_trusted_http 443 "$TRUTHGATE_PILOT_HOST" "$fixture/initial-origin.log"
proxy=$("${run[@]}" -d --restart "$restart" -e TRUTHGATE_PILOT_HOST -v "$root/docker/hybrid-admin/haproxy.cfg:/pilot.cfg:ro" \
    "$image" haproxy -f /pilot.cfg)

check() {
    local pattern=$1 file=$2
    if ! grep -Eq "$pattern" "$file"; then
        cat "$file" >&2
        docker logs "$proxy" >&2
        return 1
    fi
}

wait_for_trusted_http 8443 "$TRUTHGATE_PILOT_HOST" "$fixture/hybrid.log"
check 'Negotiated TLS1.3 group: X25519MLKEM768' "$fixture/hybrid.log"
probe X25519 "$TRUTHGATE_PILOT_HOST" > "$fixture/classical.log" 2>&1
check 'HTTP/1.[01] 200' "$fixture/classical.log"
check 'Peer Temp Key: X25519,' "$fixture/classical.log"
probe X25519MLKEM768 wrong.fixture.test > "$fixture/foreign.log" 2>&1
check 'HTTP/1.[01] 403' "$fixture/foreign.log"

reject_handshake() {
    if "${run[@]}" --rm --entrypoint timeout "$image" 4 openssl s_client -connect 127.0.0.1:8443 \
        -servername "$TRUTHGATE_PILOT_HOST" -verify_return_error "$@" </dev/null >/dev/null 2>&1; then
        echo "An incompatible handshake was accepted: $*" >&2
        return 1
    fi
}
reject_handshake -tls1_2 -CAfile /certs/origin-ca.pem
reject_handshake -tls1_3 -CAfile /certs/origin-ca.pem -verify_hostname wrong.fixture.test
reject_handshake -tls1_3 -verify_hostname "$TRUTHGATE_PILOT_HOST"

docker rm -f "$origin" >/dev/null
serve_origin wrong.fixture.test
wait_for_trusted_http 443 wrong.fixture.test "$fixture/wrong-origin-direct.log"
check 'Verified peername: wrong.fixture.test' "$fixture/wrong-origin-direct.log"
probe X25519MLKEM768 "$TRUTHGATE_PILOT_HOST" > "$fixture/wrong-origin.log" 2>&1
check 'HTTP/1.[01] 503' "$fixture/wrong-origin.log"
docker rm -f "$origin" >/dev/null
serve_origin "$TRUTHGATE_PILOT_HOST"
wait_for_trusted_http 443 "$TRUTHGATE_PILOT_HOST" "$fixture/restored-origin.log"
wait_for_trusted_http 8443 "$TRUTHGATE_PILOT_HOST" "$fixture/restored-proxy.log"

# Docker only activates its restart policy after a successful startup window.
sleep 10
docker exec "$proxy" sh -c 'kill -TERM 1'
for attempt in $(seq 1 10); do
    if [[ $(docker inspect --format '{{.RestartCount}}' "$proxy") -gt 0 ]]; then break; fi
    sleep .3
done
test "$(docker inspect --format '{{.RestartCount}}' "$proxy")" -gt 0
wait_for_trusted_http 8443 "$TRUTHGATE_PILOT_HOST" "$fixture/restarted-proxy.log"
docker logs "$proxy" > "$fixture/proxy.log" 2>&1
check 'status=200 .*group=X25519MLKEM768 .*origin_group=X25519MLKEM768' "$fixture/proxy.log"
printf '%s\n' 'PASS: stock defaults, client hybrid and classical negotiation, hybrid origin, Host restriction and origin hostname rejection and recovery, and engine restart policy'
