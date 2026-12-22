#!/usr/bin/env bash
# Runs setup.sh from start to teardown against a stand-in for AWS (stand_in.py): real Terraform, real AWS CLI, and the real image
# with the environment the task definition gives it, a Postgres that takes only TLS, and S3 under its AWS names.
#
#   deploy/aws/test/e2e.sh IMAGE        IMAGE is a local build of this repository's Dockerfile
#
# Needs docker, terraform, aws (v2), jq, openssl and python3. Never reaches AWS: it sets a local endpoint and made-up keys.
set -euo pipefail

export REGISTRY_IMAGE="${1:?usage: $0 IMAGE}"
aws="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
export STAND_IN_PREFIX="protostar-aws-e2e"
prefix="$STAND_IN_PREFIX"
host="registry.example.com"
work="$(mktemp -d)"
export STAND_IN_WORK="$work"

cleanup() {
  local code=$?
  set +e
  [[ $code == 0 ]] || { echo "FAILED. The last command's output:"; tail -40 "$work/out" 2>/dev/null; tail -20 "$work/stand-in.log" 2>/dev/null; }
  [[ -z "${stand_in:-}" ]] || kill "$stand_in" 2>/dev/null || true
  docker ps -aq --filter "name=^$prefix-" | xargs -r docker rm -f >/dev/null
  docker network rm "$prefix" >/dev/null 2>&1 || true
  docker image rm "$prefix:next" >/dev/null 2>&1 || true
  rm -rf "${work:?}"
  exit "$code"
}
trap cleanup EXIT

unset AWS_PROFILE AWS_DEFAULT_PROFILE AWS_SESSION_TOKEN
export AWS_CONFIG_FILE=/dev/null AWS_SHARED_CREDENTIALS_FILE=/dev/null AWS_EC2_METADATA_DISABLED=true AWS_PAGER=""
export AWS_ACCESS_KEY_ID=test AWS_SECRET_ACCESS_KEY=test AWS_REGION=us-east-1 AWS_MAX_ATTEMPTS=1

pass() { echo "  pass  $*"; }
fail() { echo "  FAIL  $*"; exit 1; }
# expect TEXT: the last command's output has it.
expect() { grep -qF -- "$1" "$work/out" || fail "expected in the output: $1"; pass "says: $1"; }
# run WANTED ANSWERS ARGS...: setup.sh with these lines typed, and the exit code it must have.
run() {
  local wanted="$1" answers="$2" code=0; shift 2
  printf '%b' "$answers" | PATH="$work/bin:$PATH" PROTOSTAR_POLL_SECONDS=1 PROTOSTAR_WAIT_SECONDS=240 "$aws/setup.sh" "$@" --dir "$folder" >"$work/out" 2>&1 || code=$?
  cat "$work/out" >>"$work/all-output"
  [[ $code == "$wanted" ]] || fail "setup.sh $* exited with $code, not $wanted"
}
fail_next() { curl -sf -X POST --data "$2" "$AWS_ENDPOINT_URL/_fail/$1"; }

echo "== The stand-in"
mkdir -p "$work/tls" "$work/bin" "$work/deploy"
openssl req -x509 -newkey rsa:2048 -nodes -days 2 -subj "/CN=stand-in CA" -keyout "$work/tls/ca.key" -out "$work/tls/ca.crt" 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=stand-in" -keyout "$work/tls/server.key" -out "$work/tls/server.csr" 2>/dev/null
printf 'subjectAltName=DNS:*.aaaaaaaaaa.us-east-1.rds.amazonaws.com,DNS:*.s3.us-east-1.amazonaws.com,DNS:%s\n' "$host" >"$work/tls/names"
openssl x509 -req -in "$work/tls/server.csr" -CA "$work/tls/ca.crt" -CAkey "$work/tls/ca.key" -CAcreateserial -days 2 -extfile "$work/tls/names" -out "$work/tls/server.crt" 2>/dev/null
cat "$aws/rds-global-bundle.pem" "$work/tls/ca.crt" >"$work/tls/rds-and-test.pem"
chmod -R a+rX "$work"

# The address ECS serves a task's credentials at.
docker network create --subnet 169.254.170.0/24 "$prefix" >/dev/null
docker run -d --name "$prefix-moto" --network "$prefix" --network-alias moto --ip 169.254.170.3 -p 127.0.0.1::5000 motoserver/moto:5.2.7 >/dev/null
MOTO_PORT="$(docker port "$prefix-moto" 5000 | head -1 | sed 's/.*://')"
export MOTO_PORT
docker run -d --name "$prefix-edge" --network "$prefix" --ip 169.254.170.2 \
  --network-alias protostar-registry-123456789012-us-east-1.s3.us-east-1.amazonaws.com \
  -v "$work/tls:/tls:ro" -v "$aws/test/stand_in.py:/stand_in.py:ro" --entrypoint python3 motoserver/moto:5.2.7 /stand_in.py edge >/dev/null
RELEASED_IMAGE="$(sed -n 's/.*default *= "\(ghcr.io[^"]*\)".*/\1/p' "$aws/module/variables.tf")"
export RELEASED_IMAGE
python3 "$aws/test/stand_in.py" api 2>"$work/stand-in.log" &
stand_in=$!
timeout 30 bash -c "until [[ -s $work/port ]]; do sleep 0.2; done"
# By name, because Terraform puts the account number in front of it for one S3 call.
AWS_ENDPOINT_URL="http://localhost:$(cat "$work/port")"
export AWS_ENDPOINT_URL
timeout 60 bash -c 'until aws sts get-caller-identity >/dev/null 2>&1; do sleep 1; done'

echo "== A company's account: a VPC with public, private and isolated subnets, and a certificate"
ec2() { aws ec2 "$@" --output text; }
vpc="$(ec2 create-vpc --cidr-block 10.20.0.0/16 --query Vpc.VpcId)"
subnet() { ec2 create-subnet --vpc-id "$vpc" --availability-zone "us-east-1$1" --cidr-block "10.20.$2.0/24" --query Subnet.SubnetId; }
public_a="$(subnet a 1)" public_b="$(subnet b 2)" private_a="$(subnet a 11)" private_b="$(subnet b 12)" isolated="$(subnet a 21)"
gateway="$(ec2 create-internet-gateway --query InternetGateway.InternetGatewayId)"
ec2 attach-internet-gateway --internet-gateway-id "$gateway" --vpc-id "$vpc"
nat="$(ec2 create-nat-gateway --subnet-id "$public_a" --query NatGateway.NatGatewayId)"
routes() { # routes TARGET SUBNET...
  local table target="$1"; shift
  table="$(ec2 create-route-table --vpc-id "$vpc" --query RouteTable.RouteTableId)"
  # shellcheck disable=SC2086 # an option and its value
  ec2 create-route --route-table-id "$table" --destination-cidr-block 0.0.0.0/0 $target >/dev/null
  for s in "$@"; do ec2 associate-route-table --route-table-id "$table" --subnet-id "$s" >/dev/null; done
}
routes "--gateway-id $gateway" "$public_a" "$public_b"
routes "--nat-gateway-id $nat" "$private_a" "$private_b"
certificate="$(aws acm import-certificate --certificate "fileb://$work/tls/server.crt" --private-key "fileb://$work/tls/server.key" --query CertificateArn --output text)"

# A copy of the example, as somebody keeps it in a repository of their own.
folder="$work/deploy/example"
cp -R "$aws/example" "$folder"
rm -rf "$folder/.terraform" "$folder/terraform.tfvars"
ln -s "$aws/module" "$work/deploy/module"
printf 'provider "aws" {\n  s3_use_path_style = true\n}\n' >"$folder/stand_in_override.tf"

# Every program setup.sh starts, with its arguments, to search for secrets. The plan is copied before setup.sh removes it.
for tool in terraform aws openssl jq curl; do
  # shellcheck disable=SC2016 # expanded when the shim runs
  printf '#!/usr/bin/env bash\nprintf "%%s\\n" "%s $*" >>"%s/arguments"\nfor a in "$@"; do [[ "$a" != */plan || ! -f "$a" ]] || cp "$a" "%s/kept.plan"; done\nexec "%s" "$@"\n' \
    "$tool" "$work" "$work" "$(command -v "$tool")" >"$work/bin/$tool"
  chmod +x "$work/bin/$tool"
done

settings() { # settings PRIVATE_SUBNET HOST [LINE]
  cat >"$folder/terraform.tfvars" <<TFVARS
region = "us-east-1"
host_name = "$2"
certificate_arn = "$certificate"
vpc_id = "$vpc"
load_balancer_subnet_ids = ["$public_a", "$public_b"]
private_subnet_ids = ["$1", "$private_b"]
internal = false
allowed_cidrs = ["203.0.113.0/24"]
tags = { team = "platform" }
${3:-}
TFVARS
}

echo "== Mistakes are found before anything is made"
run 1 ""
expect "cp "
cp "$aws/example/terraform.tfvars.example" "$folder/terraform.tfvars"
run 1 "" check
expect "Replace the values above"
settings "$isolated" "other.example.org"
run 1 "" check
expect "not other.example.org"
expect "$isolated has no route out"
settings "$public_a" "$host"
run 1 "" check
expect "$public_a sends its traffic to an internet gateway"
settings "$private_a" "$host"
run 0 "" check
expect "Nothing was created."
run 1 "no\n"
expect "Nothing was created."
! aws secretsmanager describe-secret --secret-id protostar-registry/registry >/dev/null 2>&1 || fail "a secret exists"
pass "answering no made nothing"

echo "== Setup, stopped at three places and run again each time"
fail_next CreateDBInstance "forced: no database today"
run 1 "yes\nyes\n"
expect "forced: no database today"
expect "run this again to continue"
before="$(aws secretsmanager get-secret-value --secret-id protostar-registry/registry --query VersionId --output text)"

settings "$private_a" "$host" 'image = "protostar-registry:does-not-exist"'
run 1 "yes\n"
expect "could not pull its image"

settings "$private_a" "$host"
fail_next RunTask "forced: no capacity"
run 1 "yes\n"
expect "Healthy: 1 task(s)"
expect "$host   CNAME   "
expect "forced: no capacity"

run 0 ""
expect "Everything is already as the settings say."
link="$(grep -oE "https://$host/join#[A-Za-z0-9-]+" "$work/out")"
pass "printed an invite link: https://$host/join#... (${#link} characters)"
[[ "$before" == "$(aws secretsmanager get-secret-value --secret-id protostar-registry/registry --query VersionId --output text)" ]] || fail "the secret was made again"
pass "the secret from the first run was kept"

echo "== The registry, with what the task definition says"
task="$(docker ps --filter "name=^$prefix-task-" --format '{{.Names}}')"
address="$(docker inspect -f "{{(index .NetworkSettings.Networks \"$prefix\").IPAddress}}" "$task")"
[[ "$(curl -sf "http://$address:8080/alive")" == Healthy ]] || fail "not true: /alive is Healthy"; pass "/alive is Healthy"
[[ "$(curl -sf "http://$address:8080/health")" == Healthy ]] || fail "not true: /health is Healthy, so the database answers"; pass "/health is Healthy, so the database answers"
curl -sf "http://$address:8080/v1/meta" | jq -e '.service == "protostar-registry"' >/dev/null || fail "not true: /v1/meta answers"; pass "/v1/meta answers"
curl -sf -H "X-Forwarded-Proto: http" -H "Host: attacker.example" "http://$address:8080/.well-known/openid-configuration" |
  jq -e --arg i "https://$host/" '.issuer == $i' >/dev/null || fail "not true: the issuer is https://$host/ whatever a request says"; pass "the issuer is https://$host/ whatever a request says"
sql() { docker exec "$prefix-postgres" psql -U registry -d registry -tAc "$1"; }
[[ "$(sql "select count(*) from pg_stat_ssl s join pg_stat_activity a using (pid) where a.client_addr is not null and s.ssl")" -ge 1 ]] || fail "not true: its database connections use TLS"; pass "its database connections use TLS"
[[ "$(sql 'select count(*) from "Invites"')" == 1 ]] || fail "not true: there is exactly one invite, after four runs"; pass "there is exactly one invite, after four runs"
aws s3api head-object --bucket protostar-registry-123456789012-us-east-1 --key .protostar-store-id >/dev/null || fail "not true: it wrote its marker to S3 with the task role's credentials"; pass "it wrote its marker to S3 with the task role's credentials"

mapfile -t environment < <(jq -r '.environment[] | "-e", "\(.name)=\(.value)"' "$work/task-environment.json")
aws secretsmanager get-secret-value --secret-id protostar-registry/registry --query SecretString --output text | jq -r '
  "PGPASSWORD=\(.database_password)",
  "OpenIddict__SigningCertificate__Base64=\(.signing_pfx)", "OpenIddict__SigningCertificate__Password=\(.signing_password)",
  "OpenIddict__EncryptionCertificate__Base64=\(.encryption_pfx)", "OpenIddict__EncryptionCertificate__Password=\(.encryption_password)"' >"$work/secret-environment"
code=0
docker run --rm --name "$prefix-untrusted" --network "$prefix" "${environment[@]}" --env-file "$work/secret-environment" "$REGISTRY_IMAGE" migrate \
  >"$work/out" 2>&1 || code=$?
[[ $code != 0 ]] || fail "it accepted a database certificate Amazon did not issue"
expect "certificate was rejected"
pass "with only Amazon's authorities, as the image has them, it refuses this database's certificate"

echo "== Again, another invite, and an upgrade"
run 0 ""
expect "invite was made earlier"
run 0 "" invite
expect "https://$host/join#"
[[ "$(sql 'select count(*) from "Invites"')" == 2 ]] || fail "not true: invite made a second one"; pass "invite made a second one"
[[ -z "$(aws logs describe-log-streams --log-group-name /ecs/protostar-registry --output json | jq -r '.logStreams[].logStreamName' |
  while read -r s; do aws logs get-log-events --log-group-name /ecs/protostar-registry --log-stream-name "$s" --query 'events[].message' --output text | grep -o 'join#' || true; done)" ]] || fail "an invite link is still in the log"
pass "no invite link is left in the log"
settings "$private_a" "$host" 'image = "protostar-registry:does-not-exist"'
run 1 "yes\n"
expect "The one before is still serving."
[[ "$(docker ps --filter "name=^$prefix-task-" --format '{{.Names}}')" == "$task" ]] || fail "the old task stopped"
docker tag "$REGISTRY_IMAGE" "$prefix:next"
settings "$private_a" "$host" "image = \"$prefix:next\""
run 0 "yes\n"
expect "Healthy: 1 task(s)"
[[ "$(docker ps --filter "name=^$prefix-task-" --format '{{.Image}}')" == "$prefix:next" ]] || fail "not true: only the new image runs"; pass "only the new image runs"

echo "== No secret where it should not be"
aws secretsmanager get-secret-value --secret-id protostar-registry/registry --query SecretString --output text | jq -r '.[]' >"$work/values"
[[ "$(wc -l <"$work/values")" == 5 ]] || fail "expected five secret values"
terraform -chdir="$folder" show -json "$work/kept.plan" >"$work/kept.plan.json"
mkdir "$work/plan.d" && (cd "$work/plan.d" && python3 -m zipfile -e "$work/kept.plan" .)
aws logs filter-log-events --log-group-name /ecs/protostar-registry --output json >"$work/task-log"
places=("$folder/terraform.tfstate" "$folder/terraform.tfstate.backup" "$work/kept.plan" "$work/kept.plan.json" "$work/plan.d" "$work/all-output" "$work/arguments" "$work/task-log" "$work/task-environment.json")
for place in "${places[@]}"; do [[ -s "$place" ]] || fail "nothing to search in $place"; done
! grep -rlFf "$work/values" "${places[@]}" || fail "a secret value is in the files above"
pass "none of the 5 values is in state, plan, output, arguments, log or task definition"
planted="planted-$(openssl rand -hex 8)"
echo "$planted" >>"$work/values"
for place in "${places[@]}"; do
  if [[ -d "$place" ]]; then copy="$work/planted.d"; cp -R "$place" "$copy"; echo "$planted" >>"$copy/tfplan"; else copy="$work/planted"; cp "$place" "$copy"; echo "$planted" >>"$copy"; fi
  grep -rqFf "$work/values" "$copy" || fail "the search misses a planted value in a copy of $place"
done
pass "the same search finds a planted value in a copy of each"

echo "== Removing it cannot lose data"
terraform -chdir="$folder" plan -destroy -input=false -out="$work/destroy" >/dev/null
terraform -chdir="$folder" apply -input=false "$work/destroy" >"$work/out" 2>&1 && fail "a plain terraform destroy succeeded"
aws rds describe-db-instances --db-instance-identifier protostar-registry >/dev/null || fail "not true: a plain terraform destroy leaves the database"; pass "a plain terraform destroy leaves the database"
aws s3api head-object --bucket protostar-registry-123456789012-us-east-1 --key .protostar-store-id >/dev/null || fail "not true: and the bucket's content"; pass "and the bucket's content"
run 0 "yes\n"
expect "Healthy: 1 task(s)"
run 1 "yes\n" teardown
expect "Nothing was removed."
fail_next DeleteDBInstance "forced: not now"
run 1 "$host\n" teardown
expect "forced: not now"
run 0 "$host\n" teardown
expect "Removed. These are left"
! aws rds describe-db-instances --db-instance-identifier protostar-registry >/dev/null 2>&1 || fail "the database is still there"
aws rds describe-db-snapshots --db-snapshot-identifier protostar-registry-final >/dev/null || fail "not true: the last snapshot exists"; pass "the last snapshot exists"
aws s3api head-object --bucket protostar-registry-123456789012-us-east-1 --key .protostar-store-id >/dev/null || fail "not true: the bucket still has its content"; pass "the bucket still has its content"
[[ "$(aws s3api get-public-access-block --bucket protostar-registry-123456789012-us-east-1 --query PublicAccessBlockConfiguration.BlockPublicPolicy)" == true ]] || fail "not true: and is still closed to the public"; pass "and is still closed to the public"
aws secretsmanager describe-secret --secret-id protostar-registry/registry >/dev/null || fail "not true: the secret exists"; pass "the secret exists"
run 1 "yes\n"
expect "exists from an earlier registry"
echo "All passed."
