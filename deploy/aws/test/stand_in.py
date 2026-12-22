"""A stand-in for AWS, for deploy/aws/test/e2e.sh.

moto answers every AWS call, but it runs nothing. This sits in front of it and adds the two services that do: when a database is
created it starts Postgres with the password it was sent, over TLS only, and when an ECS service or task is started it runs the
registry's image with exactly what the task definition says, in Docker.

  python3 stand_in.py api   on the host: AWS's API for Terraform, the CLI and setup.sh
  python3 stand_in.py edge  in a container: S3 under its real names over HTTPS, and the credentials ECS gives a task

What it cannot show is in deploy/aws/README.md, "How this is tested".
"""
import http.client
import http.server
import json
import os
import re
import ssl
import subprocess
import sys
import threading
import time
import urllib.parse

PREFIX = os.environ.get("STAND_IN_PREFIX", "protostar-aws-e2e")
REGION = "us-east-1"


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *_):
        pass

    def body(self):
        if self.headers.get("Transfer-Encoding", "").lower() == "chunked":
            data = b""
            while size := int(self.rfile.readline().split(b";")[0], 16):
                data += self.rfile.read(size)
                self.rfile.readline()
            self.rfile.readline()
            return data
        return self.rfile.read(int(self.headers.get("Content-Length") or 0))

    def answer(self, status, headers, data):
        self.send_response(status)
        for name, value in headers:
            if name.lower() not in ("content-length", "transfer-encoding", "connection", "date", "server"):
                self.send_header(name, value)
        # A HEAD answer keeps the length of what it describes.
        length = dict((n.lower(), v) for n, v in headers).get("content-length") if self.command == "HEAD" else None
        if status != 204:
            self.send_header("Content-Length", length or str(len(data)))
        self.end_headers()
        if self.command != "HEAD":
            self.wfile.write(data)

    def answer_json(self, value, status=200):
        self.answer(status, [("Content-Type", "application/x-amz-json-1.1")], json.dumps(value).encode())

    def forward(self, host, port, data):
        headers = {n: v for n, v in self.headers.items() if n.lower() not in ("transfer-encoding", "content-length", "connection")}
        headers["Content-Length"] = str(len(data))
        connection = http.client.HTTPConnection(host, port, timeout=60)
        connection.request(self.command, self.path, data, headers)
        response = connection.getresponse()
        return response.status, response.getheaders(), response.read()


# --- edge -------------------------------------------------------------------------------------------------------------


class Edge(Handler):
    def handle_any(self):
        if self.path == "/task-role-credentials":
            return self.answer_json({"AccessKeyId": "ASIATASKROLE", "SecretAccessKey": "task-role", "Token": "task-role-token",
                                     "RoleArn": "task", "Expiration": "2099-01-01T00:00:00Z"})
        # Only the role's temporary credentials may reach the store, so a request without them shows as a failure.
        if self.headers.get("X-Amz-Security-Token") != "task-role-token":
            return self.answer(403, [], b"not signed with the task role")
        self.answer(*self.forward("moto", 5000, self.body()))

    do_GET = do_PUT = do_POST = do_DELETE = do_HEAD = handle_any


def edge():
    credentials = http.server.ThreadingHTTPServer(("", 80), Edge)
    threading.Thread(target=credentials.serve_forever, daemon=True).start()
    store = http.server.ThreadingHTTPServer(("", 443), Edge)
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain("/tls/server.crt", "/tls/server.key")
    store.socket = context.wrap_socket(store.socket, server_side=True)
    store.serve_forever()


# --- api --------------------------------------------------------------------------------------------------------------

MOTO = int(os.environ.get("MOTO_PORT", "0"))
WORK = os.environ.get("STAND_IN_WORK", "")
lock = threading.RLock()
bucket_policies = {} # bucket -> policy; moto reads "deny when not over TLS" as "deny", so it does not get to see one
descriptions = {}    # security group rule -> its description, which moto forgets when the rule names a group
fail_next = {}       # operation -> the message its next call fails with
services = {}        # service name -> the definition being deployed, its task and failures, and the good one still serving
tasks = {}           # task id -> {"container", "definition", "group", "stopped": reason, "logged": lines}


def docker(*args, check=True, env=None):
    result = subprocess.run(["docker", *args], capture_output=True, text=True, env={**os.environ, **(env or {})})
    if check and result.returncode:
        raise RuntimeError(f"docker {args[0]}: {result.stderr}")
    return result


def moto(service, target, body):
    connection = http.client.HTTPConnection("127.0.0.1", MOTO, timeout=60)
    connection.request("POST", "/", json.dumps(body), {
        "X-Amz-Target": target, "Content-Type": "application/x-amz-json-1.1",
        "Authorization": f"AWS4-HMAC-SHA256 Credential=test/20260101/{REGION}/{service}/aws4_request, SignedHeaders=host, Signature=x"})
    response = connection.getresponse()
    data = json.loads(response.read() or b"{}")
    if response.status != 200:
        raise RuntimeError(f"{target}: {data}")
    return data


def ecs(operation, body):
    return moto("ecs", f"AmazonEC2ContainerServiceV20141113.{operation}", body)


def start_database(identifier, password):
    name = f"{PREFIX}-postgres"
    docker("rm", "-f", name, check=False)
    # The one rule for connections from elsewhere asks for TLS, as rds.force_ssl does. The key is copied because Postgres wants to own it.
    script = ("cp /tls/server.* /tmp && chown postgres /tmp/server.* && chmod 600 /tmp/server.key && "
              "printf 'local all all trust\\nhostssl all all all scram-sha-256\\n' > /tmp/hba && exec docker-entrypoint.sh postgres "
              "-c ssl=on -c ssl_cert_file=/tmp/server.crt -c ssl_key_file=/tmp/server.key -c hba_file=/tmp/hba")
    docker("run", "-d", "--name", name, "--network", PREFIX, "--network-alias", f"{identifier}.aaaaaaaaaa.{REGION}.rds.amazonaws.com",
           "-v", f"{WORK}/tls:/tls:ro", "-e", "POSTGRES_USER=registry", "-e", "POSTGRES_DB=registry", "-e", "POSTGRES_PASSWORD",
           "--entrypoint", "bash", "postgres:18", "-c", script, env={"POSTGRES_PASSWORD": password})


def start_task(definition_arn, group, command=()):
    definition = ecs("DescribeTaskDefinition", {"taskDefinition": definition_arn})["taskDefinition"]
    container = definition["containerDefinitions"][0]
    task = os.urandom(16).hex()
    record = tasks[task] = {"container": f"{PREFIX}-task-{task[:8]}", "definition": definition_arn, "group": group, "stopped": None, "logged": 0}

    environment = {e["name"]: e["value"] for e in container["environment"]}
    for secret in container["secrets"]:
        arn, key = re.match(r"(arn:aws:secretsmanager:[^:]+:\d+:secret:[^:]+):([^:]+)::$", secret["valueFrom"]).groups()
        environment[secret["name"]] = json.loads(moto("secretsmanager", "secretsmanager.GetSecretValue", {"SecretId": arn})["SecretString"])[key]
    # Kept for e2e.sh to compare; the values of secrets are not.
    with open(f"{WORK}/task-environment.json", "w") as file:
        json.dump({"environment": container["environment"], "secrets": container["secrets"]}, file, indent=2)
    # The one variable ECS itself adds that the registry depends on.
    environment["AWS_CONTAINER_CREDENTIALS_RELATIVE_URI"] = "/task-role-credentials"

    image = os.environ["REGISTRY_IMAGE"] if container["image"] == os.environ["RELEASED_IMAGE"] else container["image"]
    started = docker("run", "-d", "--pull", "never", "--name", record["container"], "--network", PREFIX,
                     "--memory", f"{definition['memory']}m",
                     # Trust in the stand-in's certificates, beside Amazon's: the only difference from AWS inside the container.
                     "-v", f"{WORK}/tls/rds-and-test.pem:/etc/ssl/rds/global-bundle.pem:ro",
                     "-v", f"{WORK}/tls/ca.crt:/etc/ssl/certs/stand-in-ca.pem:ro",
                     *[part for name in environment for part in ("-e", name)], image, *command, check=False, env=environment)
    if started.returncode:
        record["stopped"] = f"CannotPullContainerError: {started.stderr.strip().splitlines()[0]}"
    return task


def look_at(task):
    """Whether the task runs, is healthy, or has stopped; copies its new log lines to CloudWatch, as the awslogs driver does."""
    record = tasks[task]
    if record["stopped"] and record["logged"] is None or "CannotPull" in (record["stopped"] or ""):
        return "stopped"
    state = json.loads(docker("inspect", record["container"]).stdout)[0]
    lines = docker("logs", record["container"])
    lines = (lines.stdout + lines.stderr).splitlines()
    new = lines[record["logged"]:]
    if new:
        definition = ecs("DescribeTaskDefinition", {"taskDefinition": record["definition"]})["taskDefinition"]
        options = definition["containerDefinitions"][0]["logConfiguration"]["options"]
        stream = {"logGroupName": options["awslogs-group"], "logStreamName": f"{options['awslogs-stream-prefix']}/registry/{task}"}
        if record["logged"] == 0:
            moto("logs", "Logs_20140328.CreateLogStream", stream)
        now = int(time.time() * 1000)
        moto("logs", "Logs_20140328.PutLogEvents", {**stream, "logEvents": [{"timestamp": now, "message": line} for line in new]})
        record["logged"] = len(lines)
    if not state["State"]["Running"]:
        record["stopped"] = "Essential container in task exited"
        record["exit"] = state["State"]["ExitCode"]
        record["logged"] = None
        return "stopped"
    try:
        address = state["NetworkSettings"]["Networks"][PREFIX]["IPAddress"]
        connection = http.client.HTTPConnection(address, 8080, timeout=2)
        connection.request("GET", "/alive")
        return "healthy" if connection.getresponse().status == 200 else "running"
    except OSError:
        return "running"


def stop_others(service, keep):
    for task, record in tasks.items():
        if record["group"] == service and task != keep and not record["stopped"]:
            docker("rm", "-f", record["container"], check=False)
            record["stopped"], record["logged"] = "Scaling activity initiated by deployment", None


def tend(service):
    """One round of what the ECS scheduler does for a service, whose deployments moto does not follow after the first."""
    name, wanted = service["serviceName"], service["taskDefinition"]
    known = services.setdefault(name, {"definition": None, "good": None, "serving": None})
    if known["definition"] != wanted:
        known.update(definition=wanted, failed=0, task=start_task(wanted, name))
    state = "stopped" if known["failed"] >= 3 else look_at(known["task"])
    if state == "stopped" and known["failed"] < 3:
        known["failed"] += 1
        if known["failed"] < 3:
            known["task"] = start_task(wanted, name)
    if state == "healthy":
        known.update(good=wanted, serving=known["task"])
        stop_others(name, known["task"])

    shape = service["deployments"][0]
    service["runningCount"] = int(state in ("healthy", "running"))
    service["deployments"] = [{**shape, "status": "PRIMARY", "taskDefinition": wanted, "failedTasks": known["failed"], "runningCount": service["runningCount"],
                               "rolloutState": "COMPLETED" if state == "healthy" else "FAILED" if known["failed"] >= 3 else "IN_PROGRESS"}]
    if known["serving"] and known["serving"] != known["task"]:
        service["deployments"].append({**shape, "status": "ACTIVE", "taskDefinition": known["good"], "failedTasks": 0, "runningCount": 1, "rolloutState": "COMPLETED"})


class Api(Handler):
    def handle_any(self):
        data = self.body()
        if self.path.startswith("/_fail/"):
            fail_next[self.path.split("/")[2]] = data.decode()
            return self.answer(204, [], b"")

        # Terraform writes ?policy= and the CLI ?policy.
        bucket, _, query = self.path.partition("?")
        if query.rstrip("=") == "policy" and bucket != "/":
            if self.command == "PUT":
                bucket_policies[bucket] = data
            if self.command == "GET" and bucket in bucket_policies:
                return self.answer(200, [("Content-Type", "application/json")], bucket_policies[bucket])
            if self.command != "GET":
                return self.answer(204, [], b"")

        target = self.headers.get("X-Amz-Target", "")
        form = urllib.parse.parse_qs(data.decode("latin1")) if "urlencoded" in self.headers.get("Content-Type", "") else {}
        operation = target.split(".")[-1] or form.get("Action", [""])[0]
        with lock:
            if operation in fail_next:
                message = fail_next.pop(operation)
                if form:
                    return self.answer(400, [("Content-Type", "text/xml")],
                                       f"<ErrorResponse><Error><Type>Sender</Type><Code>Forced</Code><Message>{message}</Message></Error></ErrorResponse>".encode())
                return self.answer_json({"__type": "Forced", "message": message}, 400)

            special = getattr(self, f"on_{operation}", None) if target.startswith("AmazonEC2ContainerService") else None
            if special:
                return self.answer_json(special(json.loads(data)))
            if target.startswith("Logs_") and operation in ("GetLogEvents", "DescribeLogStreams"):
                for task in tasks:
                    look_at(task)
            status, headers, answer = self.forward("127.0.0.1", MOTO, data)
            if operation == "CreateDBInstance" and status == 200:
                start_database(form["DBInstanceIdentifier"][0], form["MasterUserPassword"][0])
            if operation.startswith("AuthorizeSecurityGroup") and "IpPermissions.1.Groups.1.Description" in form:
                descriptions[re.search(rb"sgr-[0-9a-f]+", answer)[0]] = form["IpPermissions.1.Groups.1.Description"][0].encode()
            if operation == "DescribeSecurityGroupRules":
                answer = re.sub(rb"<securityGroupRuleId>(sgr-[0-9a-f]+)</securityGroupRuleId>",
                                lambda rule: rule[0] + (b"<description>%s</description>" % descriptions[rule[1]] if rule[1] in descriptions else b""), answer)
            self.answer(status, headers, answer)

    do_GET = do_PUT = do_POST = do_DELETE = do_HEAD = do_PATCH = handle_any

    def on_DescribeServices(self, body):
        found = ecs("DescribeServices", body)
        for service in found["services"]:
            if service["status"] == "ACTIVE":
                tend(service)
        return found

    def on_UpdateService(self, body):
        if body.get("forceNewDeployment"):
            services.get(body["service"].split("/")[-1], {})["definition"] = None
        return ecs("UpdateService", body)

    def on_RunTask(self, body):
        command = body["overrides"]["containerOverrides"][0]["command"]
        task = start_task(body["taskDefinition"], "one-off", command)
        return {"tasks": [self.describe(task)], "failures": []}

    def on_DescribeTasks(self, body):
        return {"tasks": [self.describe(arn.split("/")[-1]) for arn in body["tasks"]], "failures": []}

    def on_ListTasks(self, body):
        stopped = body.get("desiredStatus") == "STOPPED"
        return {"taskArns": [self.arn(t) for t, r in reversed(tasks.items()) if r["group"] == body.get("serviceName") and bool(r["stopped"]) == stopped]}

    def on_DeleteService(self, body):
        name = body["service"].split("/")[-1]
        stop_others(name, None)
        services.pop(name, None)
        return ecs("DeleteService", body)

    @staticmethod
    def arn(task):
        return f"arn:aws:ecs:{REGION}:123456789012:task/protostar-registry/{task}"

    def describe(self, task):
        state = look_at(task)
        record = tasks[task]
        return {"taskArn": self.arn(task), "lastStatus": "STOPPED" if state == "stopped" else "RUNNING", "stoppedReason": record["stopped"], "taskDefinitionArn": record["definition"],
                "containers": [{"name": "registry", **({"exitCode": record["exit"]} if "exit" in record else {})}]}


if __name__ == "__main__":
    if sys.argv[1] == "edge":
        edge()
    else:
        server = http.server.ThreadingHTTPServer(("127.0.0.1", int(os.environ.get("STAND_IN_PORT", "0"))), Api)
        with open(f"{WORK}/port", "w") as file:
            file.write(str(server.server_port))
        server.serve_forever()
