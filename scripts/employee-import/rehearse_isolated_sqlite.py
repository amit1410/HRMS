"""Run the disposable staging preflight and backup in a private Linux network namespace."""

import base64
import contextlib
from datetime import date
import hashlib
import http.server
import io
import json
import os
from pathlib import Path
import re
import secrets
import signal
import shutil
import socket
import sqlite3
import struct
import subprocess
import sys
import tempfile
import threading
import time
from urllib import error, request
from urllib.parse import urlsplit
import xml.etree.ElementTree as ET
import zipfile

IMPORT = "/api/employees/bulk-upload"
XML = "{http://schemas.openxmlformats.org/spreadsheetml/2006/main}"


def require_isolation():
    if [name for _, name in socket.if_nameindex()] != ["lo"]:
        raise RuntimeError("Expected a network namespace containing only loopback")
    if os.readlink("/proc/self/ns/net") == os.readlink("/proc/1/ns/net"):
        raise RuntimeError("The rehearsal must use a separate network namespace")
    for family in ("-4", "-6"):
        routes = subprocess.check_output(["/usr/sbin/ip", family, "route"], text=True)
        if routes.strip():
            raise RuntimeError("The rehearsal namespace has a non-local route")


def synthetic_settings(root):
    return {
        "PATH": "/usr/bin:/bin",
        "HOME": str(root),
        "TMPDIR": str(root),
        "DOTNET_ENVIRONMENT": "Testing",
        "ASPNETCORE_ENVIRONMENT": "Testing",
        "ASPNETCORE_URLS": "http://127.0.0.1:18082",
        "Cors__AllowedOrigins__0": "http://demo01.localhost:18083",
        "Serilog__WriteTo__0__Name": "Console",
        "Serilog__MinimumLevel__Default": "Information",
        "Serilog__MinimumLevel__Override__Microsoft": "Warning",
        "Database__Provider": "Sqlite",
        "Database__CatalogProvider": "Sqlite",
        "Database__SeedDemoTenants": "true",
        "ConnectionStrings__SqliteCatalog": f"Data Source={root}/catalog.db",
        "ConnectionStrings__Sqlite": f"Data Source={root}/fallback.db",
        "Sharding__SqliteConnectionStringTemplate": f"Data Source={root}/{{shardKey}}.db",
        "Email__Provider": "Fake",
        "Sms__Provider": "Fake",
        "EmployeeBulkImportWorker__Enabled": "false",
        "LeaveReminders__Enabled": "false",
        "LeaveAccrual__Enabled": "false",
        "ConfirmationReminders__Enabled": "false",
        "WelcomeInvitations__Enabled": "false",
        "AttendanceDeviceWorker__Enabled": "false",
        "EmployeeImportStorage__Provider": "FileSystem",
        "EmployeeImportStorage__RootPath": str(root / "workbooks"),
        "EmployeeImportStorage__RetentionDays": "1",
        "EmployeeImportStorage__Encryption__ActiveKeyId": "phase8",
        "EmployeeImportStorage__Encryption__Keys__phase8": base64.b64encode(secrets.token_bytes(32)).decode(),
        **{
            f"{section}__{key}": value
            for section in ("Jwt", "PlatformJwt")
            for key, value in (
                ("SecretKey", secrets.token_urlsafe(48)),
                ("Issuer", f"phase8-{section}"),
                ("Audience", f"phase8-{section}"),
            )
        },
    }


@contextlib.contextmanager
def run_api(api, root, env, startup_mode, evidence, *, preflight=False):
    endpoint = urlsplit(env["ASPNETCORE_URLS"])
    if endpoint.scheme != "http" or endpoint.hostname != "127.0.0.1" or endpoint.port not in (18082, 18085):
        raise RuntimeError("Unexpected rehearsal API listener")
    with evidence.open("w") as log:
        process = subprocess.Popen(
            [str(api), "--contentRoot", str(root)], cwd=root,
            env=env | {"Database__StartupMode": startup_mode}, stdout=log, stderr=log,
        )
        try:
            for _ in range(300):
                if process.poll() is not None:
                    raise RuntimeError(f"API startup failed. See {evidence.name}")
                try:
                    if preflight:
                        with socket.create_connection((endpoint.hostname, endpoint.port), timeout=1):
                            break
                    with request.urlopen(f"{endpoint.geturl()}/health", timeout=1) as response:
                        if json.load(response)["status"] == "Healthy":
                            break
                except OSError:
                    time.sleep(0.2)
            else:
                raise RuntimeError(f"API health timed out. See {evidence.name}")
            yield process
        finally:
            if process.poll() is None:
                process.terminate()
                try:
                    process.wait(timeout=15)
                except subprocess.TimeoutExpired:
                    process.kill()
                    process.wait()


def inspect_db(db):
    with contextlib.closing(sqlite3.connect(f"{db.as_uri()}?mode=ro", uri=True)) as conn:
        if conn.execute("PRAGMA integrity_check").fetchone() != ("ok",):
            raise RuntimeError(f"Integrity check failed for {db.name}")
        if conn.execute("PRAGMA foreign_key_check").fetchone():
            raise RuntimeError(f"Foreign key check failed for {db.name}")
        schema = list(conn.execute("SELECT type, name, sql FROM sqlite_master ORDER BY type, name"))
        counts = {}
        for kind, name, _ in schema:
            if kind == "table":
                escaped = name.replace('"', '""')
                counts[name] = conn.execute(f'SELECT count(*) FROM "{escaped}"').fetchone()[0]
        return schema, counts


def backup_and_restore(db, backup, restore):
    with contextlib.closing(sqlite3.connect(f"{db.as_uri()}?mode=ro", uri=True)) as source:
        with contextlib.closing(sqlite3.connect(backup)) as destination:
            source.backup(destination)
    shutil.copyfile(backup, restore)
    original = inspect_db(db)
    if original != inspect_db(restore):
        raise RuntimeError(f"Restored schema or row counts differ for {db.name}")
    return {"database": db.name, "bytes": backup.stat().st_size,
            "tables": len(original[1]), "rows": sum(original[1].values())}


@contextlib.contextmanager
def serve_web(web):
    class Handler(http.server.SimpleHTTPRequestHandler):
        def __init__(self, *args, **kwargs):
            super().__init__(*args, directory=str(web), **kwargs)

        def do_GET(self):
            if self.path.startswith(("/login", "/employees", "/dashboard")):
                self.path = "/index.html"
            super().do_GET()

    with http.server.ThreadingHTTPServer(("127.0.0.1", 18083), Handler) as server:
        thread = threading.Thread(target=server.serve_forever)
        thread.start()
        try:
            with request.urlopen("http://127.0.0.1:18083/") as response:
                html = response.read().decode()
            script = re.search(r'src="(/assets/[^"]+\.js)"', html).group(1)
            with request.urlopen(f"http://127.0.0.1:18083{script}") as response:
                bundle = response.read()
            if bundle != (web / script.lstrip("/")).read_bytes() or b"demo01.localhost:18082" not in bundle:
                raise RuntimeError("Hosted frontend does not match the staging build and API target")
            yield
        finally:
            server.shutdown()
            thread.join()


def call(path, *, method="GET", token=None, payload=None, workbook=None,
         mode=None, host="demo01.localhost", status=200, binary=False):
    headers = {"Host": host}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    body = None
    if payload is not None:
        headers["Content-Type"] = "application/json"
        body = json.dumps(payload).encode()
    if workbook is not None:
        boundary = secrets.token_hex(16)
        headers["Content-Type"] = f"multipart/form-data; boundary={boundary}"
        body = (
            f'--{boundary}\r\nContent-Disposition: form-data; name="mode"\r\n\r\n{mode}\r\n'
            f'--{boundary}\r\nContent-Disposition: form-data; name="file"; filename="phase8.xlsx"\r\n'
            'Content-Type: application/vnd.openxmlformats-officedocument.spreadsheetml.sheet\r\n\r\n'
        ).encode() + workbook + f"\r\n--{boundary}--\r\n".encode()
    req = request.Request(f"http://127.0.0.1:18082{path}", data=body, headers=headers, method=method)
    try:
        response = request.urlopen(req, timeout=30)
    except error.HTTPError as exc:
        response = exc
    with response:
        if response.status != status:
            raise RuntimeError(f"{method} {path}: HTTP {response.status}, expected {status}")
        if binary:
            return response.read()
        data = json.load(response)
        return data.get("data", data)


def dispose_seed_passwords(shard, role, *, restrict=False):
    """Assign a random password to one existing synthetic staging account."""
    password = secrets.token_urlsafe(40)
    salt = secrets.token_bytes(16)
    subkey = hashlib.pbkdf2_hmac("sha512", password.encode(), salt, 100_000, 32)
    hashed = base64.b64encode(b"\x01" + struct.pack(">III", 2, 100_000, len(salt)) + salt + subkey)
    with contextlib.closing(sqlite3.connect(shard)) as conn, conn:
        row = conn.execute(
            "SELECT u.Id,u.Email FROM Users u JOIN UserRoles ur ON ur.UserId=u.Id "
            "JOIN Roles r ON r.Id=ur.RoleId WHERE r.Name=? AND u.IsActive=1 ORDER BY u.Id LIMIT 1",
            (role,),
        ).fetchone()
        if row is None:
            raise RuntimeError(f"Missing synthetic {role} account")
        conn.execute("UPDATE Users SET PasswordHash=? WHERE Id=?", (hashed.decode(), row[0]))
        if restrict:
            conn.execute("DELETE FROM UserRoles WHERE UserId=?", (row[0],))
    return {"identifier": row[1], "password": password}


def column_values(sheet, strings):
    for row in sheet.findall(f"./{XML}sheetData/{XML}row"):
        values = {}
        for cell in row.findall(f"./{XML}c"):
            value = cell.findtext(f"{XML}v")
            if cell.get("t") == "s":
                value = strings[int(value)]
            elif cell.get("t") == "inlineStr":
                value = "".join(n.text or "" for n in cell.iter(f"{XML}t"))
            values[re.match(r"[A-Z]+", cell.attrib["r"]).group()] = value
        yield values


def workbook_parts(archive):
    book = ET.fromstring(archive.read("xl/workbook.xml"))
    rels = ET.fromstring(archive.read("xl/_rels/workbook.xml.rels"))
    files = {rel.attrib["Id"]: rel.attrib["Target"] for rel in rels}
    return {
        sheet.attrib["name"]: files[sheet.attrib["{http://schemas.openxmlformats.org/officeDocument/2006/relationships}id"]]
        for sheet in book.findall(f"./{XML}sheets/{XML}sheet")
    }


def workbooks(template):
    def sheets(archive):
        files = workbook_parts(archive)
        return {name: target.lstrip("/") if target.startswith("/") else "xl/" + target
                for name, target in files.items()}

    with zipfile.ZipFile(io.BytesIO(template)) as original:
        files = sheets(original)
        strings = ["".join(t.text or "" for t in si.iter(f"{XML}t"))
                   for si in ET.fromstring(original.read("xl/sharedStrings.xml"))]
        def values(sheet):
            return list(column_values(ET.fromstring(original.read(files[sheet])), strings))
        department = values("Departments")[1]["A"]
        designation = values("Designations")[1]["A"]
        today = date.today().isoformat()

        def new_employee(index):
            return {
                "Manual Employee Code": f"P8EMP{index:03d}", "First Name *": f"PhaseEight{index}",
                "Last Name *": "Synthetic", "Aadhaar Number *": f"87777777{index:04d}",
                "PAN *": f"ABCDE{index:04d}F", "Date of Joining *": today, "Job Status *": "On Probation",
                "Employment Effective From *": today, "Department Code *": department,
                "Designation Code *": designation, "Employment Change Reason *": "NewJoining",
                "Employment Type *": "FullTime", "Official Email": f"phase8-{index}@example.test",
                "Personal Phone": "002200",
            }

        def make(employees, education):
            edits = {"Employees": employees, "EmployeeEducation": education}
            target = io.BytesIO()
            with zipfile.ZipFile(target, "w", compression=zipfile.ZIP_DEFLATED) as workbook:
                for entry in original.namelist():
                    name = next((s for s in edits if files[s] == entry), None)
                    content = original.read(entry)
                    if name is not None and edits[name]:
                        sheet = ET.fromstring(content)
                        data = sheet.find(f"{XML}sheetData")
                        columns = {header: col for col, header in values(name)[0].items()}
                        for number, record in enumerate(edits[name], 2):
                            row = data.find(f"{XML}row[@r='{number}']")
                            if row is None:
                                row = ET.SubElement(data, f"{XML}row", r=str(number))
                            for header, value in record.items():
                                address = columns[header] + str(number)
                                cell = row.find(f"{XML}c[@r='{address}']")
                                if cell is None:
                                    cell = ET.SubElement(row, f"{XML}c", r=address)
                                cell.clear()
                                cell.attrib.update(r=address, t="inlineStr")
                                ET.SubElement(ET.SubElement(cell, f"{XML}is"), f"{XML}t").text = value
                            row[:] = sorted(row, key=lambda c: (len(c.attrib["r"]), c.attrib["r"]))
                        content = ET.tostring(sheet)
                    workbook.writestr(entry, content)
            return target.getvalue()

        return [
            ("CreateOnly", make([new_employee(1)], [
                {"Employee Code": "P8EMP001", "Qualification *": "Synthetic diploma"}]), 1, ""),
            ("UpdateOnly", make([{"Manual Employee Code": "p8emp001", "Personal Phone": "#CLEAR"}], []), 1, ""),
            ("Upsert", make([{"Manual Employee Code": "P8EMP001",
                              "Personal Phone": "004400"}, new_employee(2)], [
                {"Employee Code": "P8EMP002", "Qualification *": "Synthetic degree"}]), 2, ""),
            ("UpdateOnly", make([{"Manual Employee Code": "P8EMP001", "Personal Phone": "006600"}], []), 1, "stale"),
            ("CreateOnly", make([new_employee(index) for index in range(100, 120)], []), 20, "interrupted"),
        ]


class Browser:
    origin = "http://demo01.localhost:18083"
    driver = "http://127.0.0.1:18084"

    def __init__(self, browser, root):
        self.root = root
        self.session = ""
        env = {"HOME": str(root), "PATH": "/usr/bin:/bin",
               "LD_LIBRARY_PATH": str(browser / "libs/usr/lib/x86_64-linux-gnu")}
        self.chrome = None
        self.process = subprocess.Popen(
            [str(browser / "chromedriver-linux64/chromedriver"), "--port=18084"],
            cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
        try:
            self.wait(lambda: self.request("/status", session=False))
            self.chrome = subprocess.Popen(
                [str(browser / "chrome-headless-shell-linux64/chrome-headless-shell"),
                 "--no-sandbox", "--disable-gpu", "--window-size=1600,1000", "--no-proxy-server",
                 "--host-resolver-rules=MAP demo01.localhost 127.0.0.1",
                 "--remote-debugging-address=127.0.0.1", "--remote-debugging-port=18086",
                 f"--user-data-dir={root}/browser-profile", "about:blank"],
                cwd=root, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, env=env)
            def version():
                with request.urlopen("http://127.0.0.1:18086/json/version", timeout=1) as response:
                    return json.load(response)
            self.wait(version)
            response = self.request("/session", {"capabilities": {"alwaysMatch": {
                "browserName": "chrome",
                "goog:chromeOptions": {"debuggerAddress": "127.0.0.1:18086"},
            }}}, session=False)
            self.session = response["sessionId"]
            self.request("/goog/cdp/execute", {"cmd": "Browser.setDownloadBehavior",
                                             "params": {"behavior": "allow", "downloadPath": str(root)}})
        except BaseException:
            self.close()
            raise

    def close(self):
        if self.session:
            try:
                self.request("", method="DELETE")
            except (OSError, RuntimeError):
                pass
        for process in (self.chrome, self.process):
            if process is not None and process.poll() is None:
                process.terminate()
                process.wait(timeout=15)

    def request(self, path, data=None, *, session=True, method=None):
        base = f"{self.driver}/session/{self.session}" if session else self.driver
        body = None if data is None else json.dumps(data).encode()
        req = request.Request(base + path, data=body, headers={"Content-Type": "application/json"}, method=method)
        try:
            with request.urlopen(req, timeout=30) as response:
                return json.load(response)["value"]
        except error.HTTPError as exc:
            code = json.load(exc).get("value", {}).get("error")
            if code in ("no such element", "stale element reference"):
                return None
            raise RuntimeError(f"Browser command {path} failed: {code}") from None

    @staticmethod
    def wait(action):
        for _ in range(120):
            try:
                value = action()
                if value:
                    return value
            except (ConnectionRefusedError, error.URLError):
                pass
            time.sleep(0.25)
        raise RuntimeError("WebDriver did not observe the expected staging UI state")

    def element(self, value, using="css selector"):
        return self.wait(lambda: self.request("/element", {"using": using, "value": value}))[
            "element-6066-11e4-a52e-4f735466cecf"]

    def type(self, selector, value):
        self.request(f"/element/{self.element(selector)}/value", {"text": value})

    def click(self, label):
        element = self.element(f"//button[normalize-space(.)='{label}' and not(@disabled)]", "xpath")
        self.request(f"/element/{element}/click", {})

    def open(self, route):
        self.request("/url", {"url": self.origin + route})

    def login(self, credentials):
        self.open("/login")
        self.type("#identifier", credentials["identifier"])
        self.type("#password", credentials["password"])
        self.click("Sign in")
        self.wait(lambda: not self.request("/url").endswith("/login"))
        self.open("/employees/bulk-upload")
        self.click("Download Excel Template")
        downloaded = self.root / "employee-bulk-upload-template.xlsx"
        self.wait(downloaded.exists)
        with zipfile.ZipFile(downloaded) as template:
            if not {"Employees", "Departments", "Designations"}.issubset(workbook_parts(template)):
                raise RuntimeError("Browser download did not contain the expected staging template")

    def enqueue(self, name, mode, workbook, rows):
        self.open("/employees/bulk-upload")
        option = self.element(f"select option[value='{mode}']:not(:disabled)")
        self.request(f"/element/{option}/click", {})
        file = self.root / f"{name}.xlsx"
        file.write_bytes(workbook)
        self.type("#employee-bulk-upload-file", str(file))
        self.click("Validate Workbook")
        value = self.element("//dl[@aria-label='Validation counts']//dt[.='Valid rows']/following-sibling::dd", "xpath")
        if self.request(f"/element/{value}/text") != str(rows):
            raise RuntimeError("Browser preview count did not match the workbook")
        self.click("Prepare Import")
        self.click("Review confirmation")
        self.click("Confirm and enqueue")
        pattern = r"/employees/bulk-upload/([0-9a-f-]{36})$"
        match = self.wait(lambda: re.search(pattern, self.request("/url")))
        self.element("[aria-label='Import progress counts']")
        return match.group(1)

    def result(self, operation, rows, tag, evidence):
        self.open(f"/employees/bulk-upload/{operation}")
        count = self.element("//dl[@aria-label='Import progress counts']//dt[.='Created' or .='Succeeded']/following-sibling::dd", "xpath")
        if self.request(f"/element/{count}/text") != str(rows):
            raise RuntimeError("Browser terminal count did not match worker results")
        if tag.endswith("-stale"):
            self.click("Download failed-row CSV")
            downloaded = self.root / f"employee-import-errors-{operation}.csv"
            self.wait(downloaded.exists)
            contents = downloaded.read_bytes()
            if b"changed since preparation" not in contents or b"006600" in contents:
                raise RuntimeError("Browser CSV did not contain the stale row")
            (evidence / "phase8-browser-failed-rows.csv").write_bytes(contents)
        (evidence / f"browser-{tag}.png").write_bytes(base64.b64decode(self.request("/screenshot")))


def smoke(api, root, env, evidence, browser=None):
    shard = root / "demo01-restored.db"
    admin = dispose_seed_passwords(shard, "TenantAdmin")
    employee = dispose_seed_passwords(shard, "HRManager", restrict=True)
    with run_api(api, root, env, "Disabled", evidence / "sqlite-api-smoke.log"):
        auth = call("/api/auth/login", method="POST", payload=admin)["accessToken"]
        lower = call("/api/auth/login", method="POST", payload=employee)["accessToken"]
        call(f"{IMPORT}/template", token=lower, status=403)
        call(f"{IMPORT}/template", token=auth, host="demo02.localhost", status=401)
        template = call(f"{IMPORT}/template", token=auth, binary=True)
        (evidence / "phase8-synthetic-template.xlsx").write_bytes(template)
        call("/api/employee-code-configuration", method="PUT", token=auth, payload={
            "autoGenerate": False, "assignmentMode": "Manual", "prefix": "P8EMP",
            "generationMethod": None, "separator": "-", "nextNumber": 1,
            "padding": 6, "effectiveFrom": date.today().isoformat(),
        })
        if browser:
            browser.login(admin)
    results = []
    for mode, workbook, count, scenario in workbooks(template):
        stale = scenario == "stale"
        label = f"{mode}-{scenario}" if scenario else mode
        begin = time.monotonic()
        with run_api(api, root, env, "Disabled", evidence / f"sqlite-{label}-api.log"):
            preview = call(f"{IMPORT}/validate", method="POST", token=auth, workbook=workbook, mode=mode)
            if (preview["validRows"], preview["invalidRows"]) != (count, 0):
                issues = [i["errorCode"] for row in preview["rows"] for i in row.get("issues", [])]
                raise RuntimeError(f"{mode} preview rejected staging data: {issues}")
            if browser:
                op = browser.enqueue(label, mode, workbook, count)
            else:
                prepared = call(f"{IMPORT}/prepare", method="POST", token=auth, workbook=workbook, mode=mode)
                op = prepared["operationId"]
                call(f"{IMPORT}/confirm", method="POST", token=auth, status=202, payload={
                    "operationId": op, "confirmationToken": prepared["confirmationToken"], "confirm": True,
                })
            if call(f"{IMPORT}/{op}", token=auth)["state"] != "Queued":
                raise RuntimeError("Worker-off cutover did not leave the operation queued")
        if stale:
            with contextlib.closing(sqlite3.connect(shard)) as conn, conn:
                conn.execute("UPDATE Employees SET ModifiedDate=datetime('now','+1 minute') WHERE EmployeeCode='P8EMP001'")
        enabled = env | {"EmployeeBulkImportWorker__Enabled": "true",
                         "EmployeeBulkImportWorker__PollIntervalSeconds": "1",
                         "EmployeeBulkImportWorker__TargetTenantCode": "DEMO01",
                         "EmployeeBulkImportWorker__TargetOperationId": op}
        interruption = None
        if scenario == "interrupted":
            interruption = interrupt_worker(api, root, enabled, evidence, shard, op, count)
        with run_api(api, root, enabled, "Disabled", evidence / f"sqlite-{label}-worker.log") as process:
            for _ in range(60):
                completed = call(f"{IMPORT}/{op}", token=auth)
                if completed["state"] not in ("Queued", "Claimed", "Processing"):
                    break
                time.sleep(0.25)
            expected = (0, 1, 0) if stale else (count, 0, 0)
            if (completed["succeededRows"], completed["failedRows"], completed["skippedRows"]) != expected:
                raise RuntimeError(f"{mode} worker did not commit its expected rows")
            history = call(f"{IMPORT}/history", token=auth)
            if not any(item["operationId"] == op for item in history["items"]):
                raise RuntimeError("Import was not visible in history")
            csv = call(f"{IMPORT}/{op}/failed-rows.csv", token=auth, binary=True)
            if stale and (b"changed since preparation" not in csv or b"006600" in csv):
                raise RuntimeError("Failed-row CSV did not report the stale row safely")
            if browser:
                browser.result(op, expected[0], label, evidence)
            call(f"{IMPORT}/prepare", method="POST", token=auth, workbook=workbook, mode=mode, status=409)
            rss = re.search(r"VmHWM:\s+(\d+)", Path(f"/proc/{process.pid}/status").read_text())
        results.append({"mode": mode, "scenario": scenario, "committed": expected[0], "failed": expected[1],
                        "elapsed_seconds": round(time.monotonic() - begin, 2),
                        "worker_peak_rss_kib": int(rss.group(1)) if rss else None,
                        "committed_before_interruption": interruption})
    with contextlib.closing(sqlite3.connect(shard)) as conn:
        children = conn.execute("SELECT count(*) FROM EmployeeEducationRecords "
                                "WHERE Qualification IN ('Synthetic diploma','Synthetic degree')").fetchone()[0]
        audits = conn.execute("SELECT count(*) FROM EmployeeAuditLogs WHERE ImportBatchId IS NOT NULL").fetchone()[0]
        if children != 2 or not audits:
            raise RuntimeError("Child or audit persistence did not match staging smoke expectations")
        phone = conn.execute("SELECT c.PersonalPhone FROM EmployeeContacts c JOIN Employees e ON c.EmployeeId=e.Id "
                             "WHERE e.EmployeeCode='P8EMP001'").fetchone()
        if phone != ("004400",):
            raise RuntimeError("Stale import changed the employee's saved phone")
        recovery_employees = conn.execute("SELECT count(*) FROM Employees WHERE EmployeeCode >= 'P8EMP100' "
                                          "AND EmployeeCode <= 'P8EMP119'").fetchone()[0]
        if recovery_employees != 20:
            raise RuntimeError("Interruption recovery created the wrong number of employees")
    return {"operations": results, "children": children, "audit_entries": audits,
            "cross_tenant_denied": True, "low_privilege_denied": True,
            "browser_submission": bool(browser)}


def interrupt_worker(api, root, settings, evidence, shard, operation, total):
    with run_api(api, root, settings, "Disabled", evidence / "sqlite-interrupted-first-worker.log") as process:
        with contextlib.closing(sqlite3.connect(f"{shard.as_uri()}?mode=ro", uri=True)) as conn:
            for _ in range(800):
                state, rows = conn.execute(
                    "SELECT State, SucceededRows FROM EmployeeImportOperations WHERE lower(Id)=?",
                    (operation,),
                ).fetchone()
                if state == 2 and 0 < rows < total:
                    os.kill(process.pid, signal.SIGSTOP)
                    break
                if state not in (1, 2, 8):
                    raise RuntimeError("Worker finished before the interruption could be induced")
                time.sleep(0.025)
            else:
                raise RuntimeError("Timed out waiting for a partially committed operation")
            try:
                peer_settings = settings | {"ASPNETCORE_URLS": "http://127.0.0.1:18085"}
                peer_log = evidence / "sqlite-competing-worker.log"
                with run_api(api, root, peer_settings, "Disabled", peer_log):
                    for _ in range(80):
                        if "operation_claim_not_acquired" in peer_log.read_text():
                            break
                        time.sleep(0.25)
                    else:
                        raise RuntimeError("A second worker failed to demonstrate lease exclusion")
            finally:
                process.kill()
                process.wait(timeout=15)
    with contextlib.closing(sqlite3.connect(shard)) as conn, conn:
        state, committed = conn.execute(
            "SELECT State, SucceededRows FROM EmployeeImportOperations WHERE lower(Id)=?", (operation,),
        ).fetchone()
        if state != 2 or not 0 < committed < total:
            raise RuntimeError("No recoverable operation remained after worker interruption")
        # Advance the disposable durable lease past its deadline without waiting ten minutes.
        conn.execute("UPDATE EmployeeImportOperations SET ClaimLeaseExpiresAtUtc=? WHERE lower(Id)=?",
                     ("2000-01-01 00:00:00", operation))
    return committed


def main(api, evidence, browser_option=None):
    require_isolation()
    api, evidence = Path(api).resolve(strict=True), Path(evidence).resolve(strict=True)
    if browser_option not in (None, "--browser"):
        raise RuntimeError("The optional browser flag is --browser")
    with tempfile.TemporaryDirectory(prefix="hrms-phase8-") as directory, contextlib.ExitStack() as stack:
        root = Path(directory)
        env = synthetic_settings(root)
        libraries = evidence / "icu/usr/lib/x86_64-linux-gnu"
        if libraries.is_dir():
            env["LD_LIBRARY_PATH"] = str(libraries)
        with run_api(api, root, env, "Disabled", evidence / "sqlite-preflight.log", preflight=True):
            require_isolation()
            if list(root.glob("*.db")):
                raise RuntimeError("A database appeared before preflight passed")
        print("Preflight passed. The real API bound to private loopback with its worker disabled.", flush=True)
        stack.enter_context(serve_web(evidence / "web"))
        with run_api(api, root, env, "Initialize", evidence / "sqlite-initialize.log"):
            pass
        expected = [root / f"{name}.db" for name in ("catalog", "demo01", "demo02")]
        results = [backup_and_restore(db, root / f"{db.stem}-backup.db", root / f"{db.stem}-restored.db")
                   for db in expected]
        restored_settings = env | {
            "ConnectionStrings__SqliteCatalog": f"Data Source={root}/catalog-restored.db",
            "Sharding__SqliteConnectionStringTemplate": f"Data Source={root}/{{shardKey}}-restored.db",
        }
        with run_api(api, root, restored_settings, "Disabled", evidence / "sqlite-restored-api.log"):
            pass
        report = {"isolated_loopback": True, "worker_enabled_at_preflight": False, "web_bundle_served": True,
                  "restore_api_health": True, "databases": results}
        (evidence / "sqlite-rehearsal.json").write_text(json.dumps(report, indent=2) + "\n")
        browser = Browser(evidence / "browser", root) if browser_option else None
        if browser:
            stack.callback(browser.close)
        report["smoke"] = smoke(api, root, restored_settings, evidence, browser)
        rollback_settings = env | {
            "ConnectionStrings__SqliteCatalog": f"Data Source={root}/catalog-backup.db",
            "Sharding__SqliteConnectionStringTemplate": f"Data Source={root}/{{shardKey}}-backup.db",
        }
        with run_api(api, root, rollback_settings, "Disabled", evidence / "sqlite-rollback.log"):
            if inspect_db(root / "demo01-backup.db")[1]["EmployeeImportOperations"] != 0:
                raise RuntimeError("Backup rollback contains staging import work")
        report["rollback"] = {"healthy": True, "import_operations": 0, "worker_enabled": False}
        (evidence / "sqlite-rehearsal.json").write_text(json.dumps(report, indent=2) + "\n")
        print(json.dumps(report))


if __name__ == "__main__":
    main(*sys.argv[1:])
