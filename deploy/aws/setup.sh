#!/usr/bin/env bash
# Sets up a registry in an AWS account, and later upgrades, inspects and removes it. deploy/aws/README.md is the guide.
# Every command can be run again after it stopped anywhere: each step first looks at what is already there.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

usage() {
  cat <<USAGE
usage: $0 [command] [--dir FOLDER]

  setup      (the default) check, create or update everything, wait until the registry is healthy,
             and the first time print the first administrator's invite link
  check      only check the settings and the AWS account; creates nothing
  invite     print a new administrator's invite link
  teardown   remove the registry, keeping a database snapshot, the session bucket and the secret

  --dir      the folder with main.tf and terraform.tfvars (default: $here/example)
USAGE
}

say() { printf '%s\n' "$*"; }
step() { printf '\n== %s\n' "$*"; }
die() { printf '\n%s\n' "$*" >&2; exit 1; }

command="setup"
dir="$here/example"
again="$0" # how to run this again, for the messages
while [[ $# -gt 0 ]]; do
  case "$1" in
    setup|check|invite|teardown) command="$1"; shift ;;
    --dir) [[ $# -ge 2 ]] || { usage >&2; exit 2; }; dir="$2"; again="$0 --dir $2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) usage >&2; exit 2 ;;
  esac
done

export AWS_PAGER="" TF_IN_AUTOMATION=1 TF_INPUT=0
umask 077
work="$(mktemp -d)"
trap 'rm -rf "${work:?}"' EXIT

# --- settings ---------------------------------------------------------------------------------------------------------

require_tools() {
  local tool missing="" version
  for tool in terraform aws jq openssl curl; do
    command -v "$tool" >/dev/null || missing="$missing $tool"
  done
  [[ -z "$missing" ]] || die "Install these first:$missing"

  version="$(terraform version -json | jq -r .terraform_version)"
  jq -en --arg v "$version" '$v | split(".") | (.[0] | tonumber) > 1 or ((.[0] | tonumber) == 1 and (.[1] | tonumber) >= 11)' >/dev/null ||
    die "Terraform $version is too old. 1.11 is the first version that can keep the database password out of its state."
  version="$(aws --version 2>&1)"
  [[ "$version" == aws-cli/2.* ]] || die "This needs version 2 of the AWS CLI. Found: $version"
}

read_settings() {
  local given="$dir"
  dir="$(cd "$given" 2>/dev/null && pwd)" || die "There is no folder $given."
  [[ -f "$dir/main.tf" ]] || die "$dir has no main.tf. Give --dir the folder you copied from $here/example."
  [[ -f "$dir/terraform.tfvars" ]] ||
    die "There are no settings yet. Copy the example, fill it in, and run this again:
  cp $here/example/terraform.tfvars.example $dir/terraform.tfvars"
  if grep -n REPLACE "$dir/terraform.tfvars" | grep -vE '^[0-9]+:[[:space:]]*#' >&2; then
    die "Replace the values above in $dir/terraform.tfvars."
  fi

  # Terraform itself reads the file, so whatever it accepts works here.
  terraform -chdir="$dir" init -input=false >"$work/init.log" 2>&1 || { cat "$work/init.log" >&2; die "terraform init failed, see above."; }
  echo 'jsonencode({region = var.region, host = var.host_name, certificate = var.certificate_arn, vpc = var.vpc_id, lb = var.load_balancer_subnet_ids, private = var.private_subnet_ids, internal = var.internal, name = var.name, tags = var.tags, kms = var.kms_key_arn, image = var.image})' |
    terraform -chdir="$dir" console >"$work/settings.log" 2>&1 || { cat "$work/settings.log" >&2; die "Terraform cannot read $dir/terraform.tfvars, see above."; }
  # The console prints the JSON as one quoted string, or something else when a setting has no value.
  jq -e fromjson "$work/settings.log" >"$work/settings.json" 2>/dev/null ||
    { cat "$work/settings.log" >&2; die "A required setting is missing from $dir/terraform.tfvars. Compare it with $here/example/terraform.tfvars.example."; }

  region="$(setting .region)"
  host="$(setting .host)"
  name="$(setting .name)"
  vpc="$(setting .vpc)"
  secret="$name/registry"
  export AWS_REGION="$region" AWS_DEFAULT_REGION="$region"
}

setting() { jq -r "$1 // empty" "$work/settings.json"; }
internal() { jq -e '.internal != false' "$work/settings.json" >/dev/null; }

# --- checks -----------------------------------------------------------------------------------------------------------

problems=0
ok() { say "  ok       $*"; }
problem() { say "  PROBLEM  $*"; problems=$((problems + 1)); }

# aws_json FILE ARGS...: the answer in $work/FILE. On failure the CLI's message is in $work/error.
aws_json() {
  local file="$1"; shift
  aws "$@" --output json >"$work/$file" 2>"$work/error"
}

error_line() { grep -v '^$' "$work/error" | tail -1; }

check_account() {
  aws_json identity.json sts get-caller-identity ||
    die "The AWS CLI has no working credentials: $(error_line)
Sign in first, for example with: aws sso login --profile NAME, then export AWS_PROFILE=NAME"
  account="$(jq -r .Account "$work/identity.json")"
  bucket="$name-$account-$region"
  ok "signed in to account $account as $(jq -r .Arn "$work/identity.json")"
}

check_certificate() {
  local arn status
  arn="$(setting .certificate)"
  case "$arn" in
    arn:*:acm:"$region":*) ;;
    *) problem "certificate_arn is not a certificate in $region. A load balancer takes only a certificate from its own region."; return ;;
  esac
  aws_json certificate.json acm describe-certificate --certificate-arn "$arn" || { problem "certificate: $(error_line)"; return; }
  status="$(jq -r .Certificate.Status "$work/certificate.json")"
  if [[ "$status" != ISSUED ]]; then
    problem "the certificate is $status, not ISSUED. If it waits for validation, create the DNS record that AWS Certificate Manager shows for it."
  # A wildcard covers exactly one label.
  elif ! jq -e --arg host "$host" '.Certificate | [.DomainName] + (.SubjectAlternativeNames // []) | map(ascii_downcase) | any(. == $host or . == ($host | sub("^[^.]+"; "*")))' "$work/certificate.json" >/dev/null; then
    problem "the certificate is for $(jq -r '.Certificate | [.DomainName] + (.SubjectAlternativeNames // []) | unique | join(", ")' "$work/certificate.json"), not $host."
  else
    ok "the certificate is issued and covers $host"
  fi
}

# way_out SUBNET: where the subnet's traffic to the internet goes: internet-gateway, other, or none.
way_out() {
  aws_json routes.json ec2 describe-route-tables --filters "Name=association.subnet-id,Values=$1" || return 1
  if [[ "$(jq '.RouteTables | length' "$work/routes.json")" == 0 ]]; then
    # A subnet with no route table of its own uses the VPC's main one.
    aws_json routes.json ec2 describe-route-tables --filters "Name=vpc-id,Values=$vpc" Name=association.main,Values=true || return 1
  fi
  jq -r '[.RouteTables[].Routes[]? | select(.DestinationCidrBlock == "0.0.0.0/0" and .State != "blackhole")]
         | if length == 0 then "none" elif any(.GatewayId // "" | startswith("igw-")) then "internet-gateway" else "other" end' "$work/routes.json"
}

check_subnets() {
  local list label count wrong zones
  for list in lb private; do
    label="load_balancer_subnet_ids"; [[ "$list" == lb ]] || label="private_subnet_ids"
    # shellcheck disable=SC2046 # one argument per subnet
    aws_json "$list.json" ec2 describe-subnets --subnet-ids $(setting ".${list}[]") || { problem "$label: $(error_line)"; continue; }
    count="$(jq '.Subnets | length' "$work/$list.json")"
    wrong="$(jq -r --arg vpc "$vpc" '[.Subnets[] | select(.VpcId != $vpc) | "\(.SubnetId) is in \(.VpcId)"] | join(", ")' "$work/$list.json")"
    zones="$(jq '[.Subnets[].AvailabilityZone] | unique | length' "$work/$list.json")"
    if [[ -n "$wrong" ]]; then
      problem "$label: $wrong, not in $vpc."
    elif [[ "$zones" -lt 2 ]]; then
      problem "$label: AWS needs subnets in at least two availability zones; these are in $zones."
    else
      ok "$label: $count subnets in $zones availability zones"
    fi
  done
}

check_routes() {
  local subnet way missing service image
  if ! internal; then
    for subnet in $(setting '.lb[]'); do
      way="$(way_out "$subnet")" || { problem "routes of $subnet: $(error_line)"; continue; }
      [[ "$way" == internet-gateway ]] || problem "$subnet has no route to an internet gateway, so a public load balancer there cannot be reached. Name public subnets, or set internal = true."
    done
  fi

  image="$(setting .image)"
  for subnet in $(setting '.private[]'); do
    way="$(way_out "$subnet")" || { problem "routes of $subnet: $(error_line)"; continue; }
    case "$way" in
      other) ok "$subnet has a route out" ;;
      internet-gateway)
        problem "$subnet sends its traffic to an internet gateway, which works only for a machine with a public address, and the registry gets none. Name private subnets whose route goes through a NAT gateway." ;;
      none)
        # Without a way out, every service needs an endpoint in the VPC, and the image has to come from ECR.
        aws_json endpoints.json ec2 describe-vpc-endpoints --filters "Name=vpc-id,Values=$vpc" || { problem "VPC endpoints: $(error_line)"; continue; }
        missing=""
        for service in secretsmanager logs s3 ecr.api ecr.dkr; do
          jq -e --arg s "com.amazonaws.$region.$service" 'any(.VpcEndpoints[]; .ServiceName == $s and (.State | ascii_downcase) == "available")' "$work/endpoints.json" >/dev/null || missing="$missing $service"
        done
        if [[ -n "$missing" ]]; then
          problem "$subnet has no route out (no 0.0.0.0/0 in its route table), and the VPC has no endpoint for:$missing. Add a route through a NAT gateway, or those endpoints."
        elif [[ "$image" != *.dkr.ecr."$region".amazonaws.com/* ]]; then
          problem "$subnet has no route out, so it cannot pull from ghcr.io. Copy the image to ECR in $region and set image to it."
        else
          ok "$subnet has no route out, but the VPC has every endpoint the registry needs"
        fi ;;
    esac
  done
}

# Sets secret_state to missing or present.
look_at_secret() {
  secret_state=missing
  if aws_json secret.json secretsmanager describe-secret --secret-id "$secret"; then
    [[ -z "$(jq -r '.DeletedDate // empty' "$work/secret.json")" ]] ||
      die "The secret $secret is scheduled for deletion. To go on with the same keys and database password, bring it back:
  aws secretsmanager restore-secret --region $region --secret-id $secret
Or, for a new registry with nothing to keep, delete it for good:
  aws secretsmanager delete-secret --region $region --secret-id $secret --force-delete-without-recovery"
    secret_state=present
  elif ! grep -q ResourceNotFoundException "$work/error"; then
    die "Cannot look at the secret $secret: $(error_line)"
  fi
}

database_exists() {
  if aws_json database.json rds describe-db-instances --db-instance-identifier "$name"; then return 0; fi
  grep -q DBInstanceNotFound "$work/error" || die "Cannot look at the database $name: $(error_line)"
  return 1
}

in_state() {
  terraform -chdir="$dir" state list >"$work/state" 2>/dev/null || return 1
  grep -qF "$1" "$work/state"
}

# Things with this registry's names that this folder's Terraform did not make.
check_leftovers() {
  if [[ "$secret_state" == missing ]] && database_exists; then
    die "The database $name exists, but its secret $secret does not. A new secret would have a password the database does not know,
and new token certificates would sign everybody out. Create the secret again from your backup of it (README.md, What to back up)."
  fi
  if ! in_state aws_db_instance.registry && database_exists; then
    problem "a database named $name exists that this folder's Terraform state does not know. Use the state it was made with, or set another name."
  fi
  if ! in_state aws_s3_bucket.sessions && aws_json bucket.json s3api head-bucket --bucket "$bucket"; then
    problem "the bucket $bucket exists from an earlier registry, whose sessions belong to that one's database. Empty and delete it if you do not need them, or set another name."
  fi
}

check() {
  step "Checking"
  check_account
  check_certificate
  check_subnets
  check_routes
  look_at_secret
  check_leftovers
  [[ $problems == 0 ]] || die "Nothing was changed. Fix the $problems problem(s) above in AWS or in $dir/terraform.tfvars, and run this again."
}

# --- the secret -------------------------------------------------------------------------------------------------------

confirm() {
  local answer=""
  printf '%s ' "$1"
  read -r answer || true
  # A terminal shows the answer and its line break; a pipe shows neither.
  [[ -t 0 ]] || say ""
  [[ "$answer" == yes ]]
}

# The database password and the token certificates, in one secret and one call, so there is never half of it. Values go through
# files only this user can read, never through an argument, which other users of the machine could see.
create_secret() {
  step "Creating the secret $secret"
  local certs="$work/certs"
  "$here/../../scripts/generate-token-certificates.sh" "$certs" >"$work/certs.log" 2>&1 || { cat "$work/certs.log" >&2; die "Could not make the token certificates."; }
  openssl rand -hex 24 >"$work/database-password"
  openssl base64 -A -in "$certs/signing.pfx" >"$work/signing"
  openssl base64 -A -in "$certs/encryption.pfx" >"$work/encryption"
  jq -n --rawfile database "$work/database-password" --rawfile signing "$work/signing" --rawfile encryption "$work/encryption" --rawfile passwords "$certs/passwords.env" '
    ($passwords | split("\n") | map(select(. != "") | split("=") | {(.[0]): .[1]}) | add) as $p
    | {
        database_password: ($database | rtrimstr("\n")),
        signing_pfx: $signing, signing_password: $p.OpenIddict__SigningCertificate__Password,
        encryption_pfx: $encryption, encryption_password: $p.OpenIddict__EncryptionCertificate__Password
      }' >"$work/secret-value.json"
  jq '.tags | to_entries | map({Key: .key, Value: .value})' "$work/settings.json" >"$work/tags.json"

  set -- --name "$secret" --description "Protostar registry: database password and token certificates" \
    --secret-string "file://$work/secret-value.json" --tags "file://$work/tags.json"
  [[ -z "$(setting .kms)" ]] || set -- "$@" --kms-key-id "$(setting .kms)"
  aws_json created.json secretsmanager create-secret "$@" || die "Could not create the secret: $(error_line)"
  # Not left for the end of the script: the database alone takes ten minutes.
  rm -f "$certs/signing.pfx" "$certs/encryption.pfx" "$certs/passwords.env" \
    "$work/database-password" "$work/signing" "$work/encryption" "$work/secret-value.json"
  say "Made a database password and two token certificates. Nobody has seen them; README.md says how to back them up."
}

# --- terraform -------------------------------------------------------------------------------------------------------

apply() {
  step "Planning"
  local code=0
  terraform -chdir="$dir" plan -input=false -detailed-exitcode -out="$work/plan" || code=$?
  case $code in
    0) say "Everything is already as the settings say."; return ;;
    2) ;;
    *) die "terraform plan failed, see above. It changed nothing. Fix the cause and run this again." ;;
  esac

  if terraform -chdir="$dir" show -json "$work/plan" | jq -e 'any(.resource_changes[]; (.type == "aws_db_instance" or .type == "aws_s3_bucket") and (.change.actions | index("delete")))' >/dev/null; then
    die "This plan would delete the database or the session bucket, so it was not applied. Changing name, region or kms_key_arn does that.
Undo the change, or set up a second registry in a folder of its own."
  fi

  say ""
  in_state aws_db_instance.registry || say "The first time takes about 15 minutes, most of it the database."
  confirm "Make these changes in account $account? Type yes:" || die "Nothing was changed by this plan."

  step "Applying"
  terraform -chdir="$dir" apply -input=false "$work/plan" ||
    die "terraform apply stopped, see above. What it made so far is kept: fix the cause and run this again to continue."
}

read_outputs() {
  terraform -chdir="$dir" output -json registry >"$work/registry.json" 2>/dev/null || die "There is no finished registry in $dir yet. Run $again first."
}

output() { jq -r ".$1" "$work/registry.json"; }

# --- the service -----------------------------------------------------------------------------------------------------

# explain FILE: what to do about the messages in FILE.
explain() {
  local hint=""
  if grep -q 'CannotPull' "$1"; then
    hint="The task could not pull its image. Check that the version exists, and that the private subnets reach it: ghcr.io through a NAT gateway, or ECR through NAT or endpoints. Network ACLs and firewalls count too."
  elif grep -q 'ResourceInitializationError' "$1"; then
    hint="The task could not read its secret or open its log. Check that the private subnets reach Secrets Manager and CloudWatch Logs over HTTPS, through a NAT gateway or endpoints whose security group lets the registry in. A permissions boundary or a KMS key policy can refuse it too."
  elif grep -q 'global-bundle.pem' "$1"; then
    hint="This image does not have the RDS authorities. Use v0.24.0 or newer."
  elif grep -q '28P01' "$1"; then
    hint="The database refused the password. The secret $secret was changed or made again after the database was."
  elif grep -q 'ObjectStore' "$1"; then
    hint="The registry could not use its bucket. Its log above says why. A route to S3, a permissions boundary or a KMS key policy can be the cause."
  elif grep -q 'health checks' "$1"; then
    hint="The registry started but did not answer the load balancer. Its log above says what it waited for."
  fi
  [[ -z "$hint" ]] || say "
$hint"
}

# show_log STREAM: its warnings and errors, or its last lines when it has none, also added to $work/why.
show_log() {
  local group
  group="$(output log_group)"
  aws_json events.json logs get-log-events --log-group-name "$group" --log-stream-name "$1" --limit 300 || return 0
  # The registry logs one JSON object a line. Anything else is .NET itself on its way down, without the stack.
  jq -r '
    [.events[].message | select(test("^\\s+at ") | not)]
    | (map(. as $line | try (fromjson | if .LogLevel == "Information" then empty else "\(.LogLevel): \(.Message) \(.Exception // "" | split("\n")[0])" end) catch $line) | .[-15:]) as $notable
    | if $notable == [] then .[-5:] else $notable end | .[]' "$work/events.json" >"$work/log"
  [[ -s "$work/log" ]] || return 0
  cat "$work/log" >>"$work/why"
  say "Its log ($group, $1):"
  cut -c1-600 "$work/log" | sed 's/^/  /'
}

# show_stopped TASK...: why those of the current version stopped, also added to $work/why.
show_stopped() {
  aws_json stopped.json ecs describe-tasks --cluster "$(output cluster)" --tasks "$@" || return 0
  jq -r --arg definition "$(output task_definition_arn)" '
    .tasks[] | select(.taskDefinitionArn == $definition)
    | .stoppedReason, (.containers[]? | .reason, (if .exitCode then "the registry exited with code \(.exitCode)" else null end)) | select(. != null)' "$work/stopped.json" |
    sort -u | tee -a "$work/why" | sed 's/^/  /'
}

show_failure() {
  local stream
  : >"$work/why"
  say ""
  say "What AWS says about it:"
  jq -r '.services[0].events[:5][]?.message' "$work/service.json" | tee -a "$work/why" | sed 's/^/  /'
  if aws_json tasks.json ecs list-tasks --cluster "$(output cluster)" --service-name "$(output service)" --desired-status STOPPED &&
    [[ "$(jq '.taskArns | length' "$work/tasks.json")" != 0 ]]; then
    # shellcheck disable=SC2046 # one argument per task
    show_stopped $(jq -r '.taskArns[:5][]' "$work/tasks.json")
  fi
  if aws_json streams.json logs describe-log-streams --log-group-name "$(output log_group)" --order-by LastEventTime --descending --max-items 1; then
    stream="$(jq -r '.logStreams[0].logStreamName // empty' "$work/streams.json")"
    [[ -z "$stream" ]] || show_log "$stream"
  fi
  explain "$work/why"
}

look_at_service() {
  aws_json service.json ecs describe-services --cluster "$(output cluster)" --services "$(output service)" || die "Cannot look at the service: $(error_line)"
}

deployment() { jq -r ".services[0].deployments | map(select(.status == \"PRIMARY\"))[0] | $1" "$work/service.json"; }

wait_until_healthy() {
  step "Waiting until the registry is healthy"
  local wanted deadline state failed
  wanted="$(output task_definition_arn)"
  deadline=$((SECONDS + ${PROTOSTAR_WAIT_SECONDS:-1200}))

  # AWS gives up on a deployment that keeps failing and does not try again by itself, also not once the cause is gone.
  look_at_service
  if [[ "$(deployment '.rolloutState == "FAILED" or ((.failedTasks // 0) > 0 and .runningCount == 0)')" == true ]]; then
    say "The last start failed. Starting it again."
    aws_json update.json ecs update-service --cluster "$(output cluster)" --service "$(output service)" --task-definition "$wanted" --force-new-deployment ||
      die "Could not start it again: $(error_line)"
  fi
  say "Usually two or three minutes."

  while :; do
    look_at_service
    state="$(deployment .rolloutState)"
    failed="$(deployment '.failedTasks // 0')"
    if [[ "$(deployment .taskDefinition)" != "$wanted" ]]; then
      show_failure
      die "The new version did not start, so AWS went back to the one before, which is still serving. Fix the cause and run this again."
    fi
    [[ "$state" != COMPLETED ]] || break
    # Two is not a hiccup. AWS itself would go on for much longer.
    if [[ "$state" == FAILED || "$failed" -ge 2 ]]; then
      show_failure
      [[ "$(jq '[.services[0].deployments[] | select(.status == "ACTIVE") | .runningCount] | add // 0' "$work/service.json")" == 0 ]] ||
        die "The new version does not start. The one before is still serving. Fix the cause and run this again."
      die "The registry does not start. Fix the cause and run this again; nothing has to be removed first."
    fi
    if [[ $SECONDS -ge $deadline ]]; then
      show_failure
      die "The registry is not healthy yet. If its log shows it working on a migration, run this again to keep waiting."
    fi
    sleep "${PROTOSTAR_POLL_SECONDS:-10}"
  done
  say "Healthy: $(deployment .runningCount) task(s) running, and the load balancer gets an answer."
}

show_address() {
  if curl -s -m 10 "https://$host/v1/meta" 2>/dev/null | jq -e '.service == "protostar-registry"' >/dev/null 2>&1; then
    say "https://$host answers."
    return
  fi
  step "One thing for you to do: DNS"
  say "https://$host does not answer from this computer yet. Create this record, if you have not:"
  say ""
  say "  $host   CNAME   $(output load_balancer_dns_name)"
  say ""
  say "(In Route 53, an alias A record to the same load balancer.)"
  ! internal || say "The load balancer is internal: open the registry from a network that reaches the VPC and is in allowed_cidrs."
}

# --- the invite -----------------------------------------------------------------------------------------------------

# Runs the registry's own create-invite as a one-off task. The link reaches us through the task's log, so the log stream is deleted
# once the link is read.
invite() {
  step "Making an administrator's invite"
  local group network task stream link="" try
  group="$(output log_group)"
  network="$(jq -c '{awsvpcConfiguration: {subnets: .task_subnet_ids, securityGroups: [.task_security_group_id], assignPublicIp: "DISABLED"}}' "$work/registry.json")"
  aws_json task.json ecs run-task --cluster "$(output cluster)" --launch-type FARGATE --task-definition "$(output task_definition_arn)" \
    --network-configuration "$network" --propagate-tags TASK_DEFINITION \
    --overrides '{"containerOverrides":[{"name":"registry","command":["create-invite","--admin"]}]}' || die "Could not start the invite task: $(error_line)
The registry itself is running. Run $again invite to try again."
  task="$(jq -r '.tasks[0].taskArn // empty' "$work/task.json")"
  [[ -n "$task" ]] || die "AWS did not start the invite task: $(jq -r '[.failures[]?.reason] | join(", ")' "$work/task.json"). Run $again invite to try again."
  stream="registry/registry/${task##*/}"
  say "Takes about a minute."
  aws ecs wait tasks-stopped --cluster "$(output cluster)" --tasks "$task" 2>"$work/error" ||
    die "The invite task did not finish: $(error_line). Run $again invite to try again."

  # The log can arrive a few seconds after the task has stopped.
  for try in 1 2 3 4 5 6 7 8 9 10; do
    if aws_json events.json logs get-log-events --log-group-name "$group" --log-stream-name "$stream" --start-from-head; then
      link="$(jq -r --arg start "https://$host/join#" '[.events[].message | select(startswith($start))][0] // empty' "$work/events.json")"
      [[ -z "$link" ]] || break
    fi
    [[ $try == 10 ]] || sleep "${PROTOSTAR_POLL_SECONDS:-3}"
  done
  if [[ -z "$link" ]]; then
    : >"$work/why"
    say ""
    show_stopped "$task"
    show_log "$stream"
    explain "$work/why"
    die "The invite task made no link, see above. The registry itself is running. Run $again invite to try again."
  fi

  say ""
  say "  $link"
  say ""
  say "Open it within 24 hours to make an administrator's account. It works once, and whoever has it can use it."
  say "Administrators invite everybody else at https://$host/invites."
  aws logs delete-log-stream --log-group-name "$group" --log-stream-name "$stream" 2>"$work/error" ||
    say "The link is also in the log $group, stream $stream, which could not be deleted: $(error_line)"
  aws secretsmanager tag-resource --secret-id "$secret" --tags Key=protostar-first-invite,Value=made 2>"$work/error" ||
    say "Could not note that the first invite was made ($(error_line)), so the next setup makes another."
}

first_invite_made() {
  aws_json secret.json secretsmanager describe-secret --secret-id "$secret" &&
    jq -e 'any(.Tags[]?; .Key == "protostar-first-invite")' "$work/secret.json" >/dev/null
}

# --- commands -------------------------------------------------------------------------------------------------------

setup() {
  check
  if [[ "$secret_state" == missing ]]; then
    step "Before anything is created"
    say "  AWS account  $account"
    say "  region       $region"
    say "  address      https://$host"
    say ""
    say "Passkeys belong to $host for good. If the registry moves to another host name later, no passkey works there."
    say "A load balancer, a running task and a database cost money from the moment they exist."
    confirm "Is this the right account, and the host name to keep? Type yes:" || die "Nothing was created."
    create_secret
  fi
  apply
  read_outputs
  wait_until_healthy
  show_address
  if first_invite_made; then
    say ""
    say "The first administrator's invite was made earlier. For another: $again invite"
  else
    invite
  fi
}

teardown() {
  local answer="" snapshot="$name-final" address
  step "Removing the registry"
  check_account
  in_state module.registry || die "Terraform knows of no registry in $dir, so there is nothing to remove."
  say "This stops https://$host and removes its tasks, load balancer, roles, log and database instance."
  say "It keeps a last snapshot of the database, the bucket $bucket and the secret $secret."
  printf 'Type the host name to go on: '
  read -r answer || true
  [[ -t 0 ]] || say ""
  [[ "$answer" == "$host" ]] || die "Nothing was removed."

  if database_exists && [[ "$(jq -r '.DBInstances[0].DBInstanceStatus' "$work/database.json")" != deleting ]]; then
    ! aws_json snapshot.json rds describe-db-snapshots --db-snapshot-identifier "$snapshot" ||
      die "A snapshot named $snapshot exists from an earlier teardown, and the last snapshot of this database needs the name. Copy it to
another name if you want to keep it, delete it, and run this again. Nothing was removed."
    grep -q DBSnapshotNotFound "$work/error" || die "Cannot look at the snapshots: $(error_line)"
    aws_json database.json rds modify-db-instance --db-instance-identifier "$name" --no-deletion-protection --apply-immediately ||
      die "Could not lift the database's deletion protection: $(error_line)"
  fi

  # Everything but the bucket and its settings, which stay as they are.
  set --
  while IFS= read -r address; do set -- "$@" "-target=$address"; done \
    < <(grep '^module\.registry\.aws_' "$work/state" | grep -v '^module\.registry\.aws_s3_bucket')
  if [[ $# -gt 0 ]]; then
    terraform -chdir="$dir" destroy -input=false -auto-approve "$@" ||
      die "terraform destroy stopped, see above. No data was deleted. Fix the cause and run this again to continue."
  fi
  if in_state module.registry; then
    set --
    while IFS= read -r address; do set -- "$@" "$address"; done < <(grep '^module\.registry\.' "$work/state")
    terraform -chdir="$dir" state rm "$@" >/dev/null
  fi

  step "Removed. These are left, and AWS charges for them"
  say "  the database's last snapshot   $snapshot, and its automatic backups for up to 7 days"
  say "  every session's content        s3://$bucket"
  say "  password and certificates      $secret"
  say ""
  say "Only if nobody needs them any more:"
  say "  aws rds delete-db-snapshot --region $region --db-snapshot-identifier $snapshot"
  say "  aws secretsmanager delete-secret --region $region --secret-id $secret"
  say "  and in the S3 console, Empty and then Delete the bucket $bucket (it keeps old versions, which the CLI's rb --force leaves)"
}

require_tools
read_settings
case "$command" in
  check) check; say ""; say "Everything checked is fine. Nothing was created." ;;
  setup) setup ;;
  invite) read_outputs; invite ;;
  teardown) teardown ;;
esac
