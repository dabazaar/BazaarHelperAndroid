package com.bazzarhelper.android.sync;

import com.bazzarhelper.android.Diag;
import android.content.Context;
import android.database.Cursor;
import com.bazzarhelper.android.data.RecordDatabase;
import java.io.*;
import java.nio.channels.*;
import java.nio.charset.StandardCharsets;
import java.security.MessageDigest;
import java.time.Instant;
import java.util.*;
import org.json.*;

/** Durable, account-scoped outbox. Networking never runs inside a database transaction. */
public final class SyncEngine {
  public interface Transport {
    JSONObject request(String method, String path, String token, JSONObject body) throws Exception;
  }

  public final RecordDatabase db;
  private final Transport api;
  private final String collectorVersion;

  public SyncEngine(Context c) {
    this(new RecordDatabase(c), new HttpApi(), packageVersion(c));
  }

  public SyncEngine(RecordDatabase db, Transport api) {
    this(db, api, null);
  }

  private SyncEngine(RecordDatabase db, Transport api, String collectorVersion) {
    this.db = db;
    this.api = api;
    this.collectorVersion = collectorVersion;
  }

  private static String packageVersion(Context context) {
    try { return context.getPackageManager().getPackageInfo(context.getPackageName(), 0).versionName; }
    catch (android.content.pm.PackageManager.NameNotFoundException error) {
      throw new IllegalStateException("Cannot read collector package version", error);
    }
  }

  public JSONObject login() throws Exception {
    JSONObject s =
        db.transaction(
            () -> {
              JSONObject previous = db.session();
              if (!previous.optString("token").isEmpty())
                throw new IllegalStateException("请先退出当前登录");
              String client = db.get("clientUuid", UUID.randomUUID().toString());
              db.put("clientUuid", client);
              JSONObject next =
                  new JSONObject()
                      .put("generation", UUID.randomUUID().toString())
                      .put("token", UUID.randomUUID() + "-" + UUID.randomUUID())
                      .put("clientUuid", client);
              db.session(next);
              return next;
            });
    JSONObject qr =
        api.request(
            "POST",
            "/binding-sessions",
            "",
            new JSONObject()
                .put("protocolVersion", 3)
                .put("clientUuid", s.getString("clientUuid"))
                .put("deviceToken", s.getString("token"))
                .put("displayName", "大巴扎助手 Android")
                .put("platform", "android"));
    db.transaction(
        () -> {
          if (db.isCurrent(s)) {
            s.put("nonce", qr.getString("nonce")).put("expiresAt", qr.getString("expiresAt"));
            db.session(s);
          }
          return null;
        });
    return qr;
  }

  public boolean poll() throws Exception {
    JSONObject s = db.session();
    if (s.optString("nonce").isEmpty()) return false;
    JSONObject p = api.request("GET", "/binding-sessions/" + s.getString("nonce"), "", null);
    if (!"bound".equals(p.optString("status"))) return false;
    JSONObject me = api.request("GET", "/device", s.getString("token"), null);
    return db.transaction(
        () -> {
          if (!db.isCurrent(s)) return false;
          String owner = me.getString("accountId");
          if (owner.isEmpty()) throw new IOException("无效账号");
          s.put("owner", owner)
              .put("alias", me.optString("accountAlias", "微信账号"))
              .put("nickname", me.optString("nickname", ""))
              .put("avatarUrl", me.optString("avatarUrl", ""))
              .put("checkedAt", System.currentTimeMillis())
              .put("rotatedAt", System.currentTimeMillis());
          s.remove("nonce");
          db.session(s);
          db.getWritableDatabase()
              .execSQL(
                  "INSERT OR REPLACE INTO sessions(stamp,owner) VALUES(?,?)",
                  new Object[] {s.getString("generation"), owner});
          return true;
        });
  }

  /** Verifies device binding with /device and refreshes profile fields; clears local session on 401. */
  public boolean checkSession() throws Exception {
    JSONObject s = db.session();
    String owner = s.optString("owner");
    String token = s.optString("token");
    if (owner.isEmpty() || token.isEmpty()) return false;
    try {
      JSONObject me = api.request("GET", "/device", token, null);
      if (!owner.equals(me.optString("accountId"))) throw new HttpApi.HttpFailure(401);
      db.transaction(
          () -> {
            if (db.isCurrent(s)) {
              s.put("alias", me.optString("accountAlias", s.optString("alias", "微信账号")))
                  .put("nickname", me.optString("nickname", ""))
                  .put("avatarUrl", me.optString("avatarUrl", ""))
                  .put("checkedAt", System.currentTimeMillis());
              db.session(s);
            }
            return null;
          });
      return true;
    } catch (HttpApi.HttpFailure failure) {
      if (failure.status == 401) {
        db.transaction(
            () -> {
              if (db.isCurrent(s)) {
                db.session(new JSONObject());
                db.put("syncStatus", "设备已解绑或登录已失效，请重新扫码");
              }
              return null;
            });
        return false;
      }
      throw failure;
    }
  }

  /** Drops an unclaimed binding session so a fresh code / link can be requested. */
  public void abandonLogin() throws Exception {
    db.transaction(
        () -> {
          JSONObject s = db.session();
          if (!s.optString("owner").isEmpty()) throw new IllegalStateException("请先退出当前登录");
          db.session(new JSONObject());
          return null;
        });
  }

  public void logout() throws Exception {
    db.transaction(
        () -> {
          JSONObject s = db.session();
          com.bazzarhelper.android.data.CredentialCipher cipher =
              new com.bazzarhelper.android.data.CredentialCipher(
                  "com.bazzarhelper.android.revokes");
          String saved = db.get("revokes", "");
          JSONArray revokes = new JSONArray(saved.isEmpty() ? "[]" : cipher.decrypt(saved));
          if (!s.optString("token").isEmpty()) revokes.put(s.getString("token"));
          if (!s.optString("nextToken").isEmpty()) revokes.put(s.getString("nextToken"));
          db.put(
              "revokes",
              new com.bazzarhelper.android.data.CredentialCipher("com.bazzarhelper.android.revokes")
                  .encrypt(revokes.toString()));
          db.session(new JSONObject());
          return null;
        });
  }

  public String stamp() throws Exception {
    JSONObject s = db.session();
    return s.optString("owner").isEmpty() ? "" : s.optString("generation");
  }

  public void beginRun(JSONObject data) throws Exception {
    String id = data.getString("runId");
    validId(id);
    String hero = data.optString("playerHero", "");
    if ("null".equals(hero)) hero = "";
    String owner = "";
    try {
      owner = db.session().optString("owner", "");
    } catch (Exception ignored) {
    }
    db.getWritableDatabase()
        .execSQL(
            "INSERT INTO run_facts(id,started,mode,facts,hero,owner) VALUES(?,?,?,?,?,?)"
                + " ON CONFLICT(id) DO UPDATE SET mode=COALESCE(excluded.mode,mode),"
                + " facts=CASE WHEN ended IS NOT NULL THEN facts ELSE COALESCE(excluded.facts,facts) END,"
                + " hero=COALESCE(NULLIF(excluded.hero,''),hero),"
                + " owner=COALESCE(NULLIF(owner,''),NULLIF(excluded.owner,''))",
            new Object[] {
              id,
              Instant.now().toString(),
              data.isNull("gameMode") ? null : data.getString("gameMode"),
              data.has("victories") || data.has("prestige") ? select(data, "victories losses finalDay prestige").toString() : null,
              hero,
              owner
            });
  }

  public void saveSeasonRank(String id, String stamp, JSONObject rank) throws Exception {
    validId(id);
    db.transaction(() -> {
      JSONObject session = db.session();
      String owner = session.optString("owner");
      if (owner.isEmpty() || !stamp.equals(session.optString("generation"))) return null;
      db.getWritableDatabase().execSQL(
          "UPDATE run_facts SET season_rank=? WHERE id=? AND owner=? AND mode='Ranked'"
              + " AND ended IS NOT NULL AND season_rank IS NULL",
          new String[] {rank.toString(), id, owner});
      return null;
    });
  }

  public void completeRun(String id, Integer prestige) {
    try {
      String stored = null;
      try (Cursor c = db.getReadableDatabase().rawQuery("SELECT facts FROM run_facts WHERE id=?", new String[] {id})) {
        if (c.moveToFirst() && !c.isNull(0)) stored = c.getString(0);
      }
      JSONObject facts = stored == null || stored.isEmpty() ? new JSONObject() : new JSONObject(stored);
      if (prestige != null) facts.put("prestige", prestige);
      db.getWritableDatabase()
          .execSQL(
              "UPDATE run_facts SET ended=COALESCE(ended,?), facts=? WHERE id=?",
              new Object[] {Instant.now().toString(), facts.length() == 0 ? null : facts.toString(), id});
    } catch (Exception e) {
      db.getWritableDatabase()
          .execSQL(
              "UPDATE run_facts SET ended=COALESCE(ended,?) WHERE id=?",
              new Object[] {Instant.now().toString(), id});
    }
  }

  public void capture(String stamp, JSONObject envelope) throws Exception {
    String run = envelope.getString("runId");
    validId(run);
    JSONObject detail = envelope.getJSONObject("detail"), battle = detail.getJSONObject("battle");
    String id = battle.getString("battleId");
    validId(id);
    if (!Arrays.asList("win", "loss").contains(battle.getString("result")))
      throw new IOException("无效战果");
    // Only player-vs-player fights are uploaded: a monster/PvE opponent has no hero (EHero.Common is
    // the enum default), so a missing or "Common" hero means the record is not a PvP battle.
    String opponentHero = battle.optString("opponentHero", "");
    if (opponentHero.isEmpty() || "Common".equals(opponentHero)) {
      Diag.i("capture", "skip non-player battle · opponentHero=" + opponentHero);
      throw new IOException("非玩家对战，不上报");
    }
    if (envelope.toString().length() > 1024 * 1024) throw new IOException("记录过大");
    // Only protocol fields enter the durable record, never arbitrary game objects.
    JSONObject clean =
        new JSONObject()
            .put("runId", run)
            .put(
                "detail",
                new JSONObject()
                    .put(
                        "battle",
                        select(
                            battle,
                            "battleId recordedAt day hour playerHero opponentHero result durationMs"
                                + " captureStatus playerGold"))
                    .put(
                        "cards",
                        cleanArray(
                            detail.optJSONArray("cards"),
                            100,
                            "side zone templateId instanceId name tier size enchant tagsJson"
                                + " attributesJson boardSection socket position"))
                    .put(
                        "metrics",
                        cleanArray(
                            detail.optJSONArray("metrics"),
                            10000,
                            "side sourceInstanceId sourceKind metric value unit eventCount"
                                + " coverage")));
    if (collectorVersion != null) clean.getJSONObject("detail").getJSONObject("battle").put("collector",
        new JSONObject().put("platform", "android").put("version", collectorVersion));
    for (String k : new String[] {"gameDataEtag", "dataVersion", "dataVersionSource"})
      if (envelope.has(k)) clean.put(k, envelope.get(k));
    JSONObject capturedTimeline = detail.optJSONObject("useTimeline");
    JSONObject timeline = capturedTimeline == null ? null : select(capturedTimeline, "schemaVersion frameMs durationMs");
    if (timeline != null) timeline.put("sources", cleanTimelineSources(capturedTimeline.optJSONArray("sources")));
    db.transaction(
        () -> {
          String owner = stamp.isEmpty() ? "" : db.owner(stamp);
          if (owner == null) throw new IOException("无效归属");
          db.getWritableDatabase()
              .execSQL(
                  "INSERT OR IGNORE INTO run_facts(id,started) VALUES(?,?)",
                  new Object[] {run, battle.getString("recordedAt")});
          // Same account + stable battle ID is idempotent; enriched captures replace earlier
          // partial data.
          db.getWritableDatabase()
              .execSQL(
                  "INSERT OR REPLACE INTO battles(owner,id,run_id,recorded,payload)"
                      + " VALUES(?,?,?,?,?)",
                  new Object[] {owner, id, run, battle.getString("recordedAt"), clean.toString()});
          if (timeline != null) db.getWritableDatabase().execSQL(
              "INSERT OR REPLACE INTO battle_use_timelines(owner,id,run_id,payload) VALUES(?,?,?,?)",
              new Object[] {owner, id, run, timeline.toString()});
          return null;
        });
  }

  public void sync() throws Exception {
    try (RandomAccessFile file = new RandomAccessFile(db.uploadLock(), "rw");
        FileChannel ch = file.getChannel()) {
      FileLock lock;
      try {
        lock = ch.tryLock();
      } catch (OverlappingFileLockException busy) {
        return;
      }
      if (lock == null) return;
      JSONObject activeSession = null;
      try {
        revokePending();
        JSONObject s = db.session();
        activeSession = s;
        String owner = s.optString("owner");
        if (owner.isEmpty()) return;
        if (System.currentTimeMillis() - s.optLong("checkedAt") > 60000L) {
          JSONObject me = api.request("GET", "/device", s.getString("token"), null);
          if (!owner.equals(me.optString("accountId"))) throw new IOException("账号不匹配");
          db.transaction(
              () -> {
                if (db.isCurrent(s)) {
                  s.put("alias", me.optString("accountAlias", s.optString("alias", "微信账号")))
                      .put("nickname", me.optString("nickname", ""))
                      .put("avatarUrl", me.optString("avatarUrl", ""))
                      .put("checkedAt", System.currentTimeMillis());
                  db.session(s);
                }
                return null;
              });
        }
        rotateIfDue(s);
        for (String run : db.runsForUpload(owner)) {
          if (!db.isCurrent(s)) return;
          List<JSONObject> battles = db.records(owner, run);
          JSONObject summary;
          try {
            summary = summarize(owner, run, battles);
          } catch (Exception broken) {
            // One unreadable run must not stop the others from syncing.
            Diag.e("sync", "run summary failed · " + run, broken);
            continue;
          }
          upload(s, "run", run, summary);
          for (JSONObject b : battles) {
            if (!db.isCurrent(s)) return;
            upload(
                s,
                "battle",
                b.getJSONObject("detail").getJSONObject("battle").getString("battleId"),
                b);
            uploadUseTimeline(s, run, b.getJSONObject("detail").getJSONObject("battle").getString("battleId"));
          }
        }
        db.put("syncStatus", "同步完成 · " + Instant.now().toString());
      } catch (HttpApi.HttpFailure failure) {
        if (failure.status == 401 && activeSession != null) {
          JSONObject expected = activeSession;
          db.transaction(
              () -> {
                if (db.isCurrent(expected)) {
                  db.session(new JSONObject());
                  db.put("syncStatus", "设备已解绑或登录已失效，请重新扫码");
                }
                return null;
              });
        }
        throw failure;
      } finally {
        lock.release();
      }
    }
  }

  private void rotateIfDue(JSONObject s) throws Exception {
    String candidate = s.optString("nextToken");
    long now = System.currentTimeMillis();
    if (candidate.isEmpty()
        && now - s.optLong("rotatedAt", s.optLong("checkedAt", now)) < 7 * 86400000L) return;
    if (candidate.isEmpty()) {
      candidate = UUID.randomUUID() + "-" + UUID.randomUUID();
      final String pending = candidate;
      boolean saved =
          db.transaction(
              () -> {
                if (!db.isCurrent(s)) return false;
                s.put("nextToken", pending);
                db.session(s);
                return true;
              });
      if (!saved) return;
    }
    try {
      JSONObject me = api.request("GET", "/device", candidate, null);
      if (!s.getString("owner").equals(me.optString("accountId"))) throw new IOException("刷新账号不匹配");
    } catch (HttpApi.HttpFailure failure) {
      if (failure.status != 401) throw failure;
      api.request(
          "POST",
          "/device/token/refresh",
          s.getString("token"),
          new JSONObject().put("deviceToken", candidate));
    }
    final String next = candidate;
    db.transaction(
        () -> {
          if (db.isCurrent(s)) {
            s.put("token", next).put("rotatedAt", System.currentTimeMillis());
            s.remove("nextToken");
            db.session(s);
          }
          return null;
        });
  }

  private void revokePending() throws Exception {
    String stored = db.get("revokes", "");
    if (stored.isEmpty()) return;
    com.bazzarhelper.android.data.CredentialCipher c =
        new com.bazzarhelper.android.data.CredentialCipher("com.bazzarhelper.android.revokes");
    JSONArray list = new JSONArray(c.decrypt(stored));
    for (int i = 0; i < list.length(); i++) {
      String token = list.getString(i);
      try {
        api.request("DELETE", "/device/binding", token, null);
      } catch (HttpApi.HttpFailure e) {
        if (e.status != 401) throw e;
      }
      db.transaction(
          () -> {
            JSONArray current = new JSONArray(c.decrypt(db.get("revokes", stored))),
                left = new JSONArray();
            for (int j = 0; j < current.length(); j++)
              if (!token.equals(current.getString(j))) left.put(current.get(j));
            db.put("revokes", c.encrypt(left.toString()));
            return null;
          });
    }
  }

  /** Whether new runs are published to the community: on by default, like the desktop client. */
  public boolean shareRuns() {
    return !"false".equals(db.get("shareRuns", "true"));
  }

  public void shareRuns(boolean enabled) {
    db.put("shareRuns", enabled ? "true" : "false");
  }

  private JSONObject summarize(String owner, String run, List<JSONObject> records) throws Exception {
    JSONObject last = records.isEmpty() ? null : records.get(records.size() - 1),
        b = last == null ? null : last.getJSONObject("detail").getJSONObject("battle");
    int wins = 0, losses = 0;
    for (JSONObject e : records)
      if ("win".equals(e.getJSONObject("detail").getJSONObject("battle").getString("result")))
        wins++;
      else losses++;
    // A run exists from its first message, so the mini program can show and share it while the first
    // fight is still ahead; the desktop client behaves the same way. Sharing new runs is on by default
    // there, so the flag matches it.
    JSONObject r =
        new JSONObject()
            .put("runId", run)
            .put("victories", wins)
            .put("losses", losses)
            .put("shareEnabled", shareRuns())
            .put("sharePolicyVersion", 1);
    if (b != null) r.put("hero", b.optString("playerHero")).put("finalDay", b.optInt("day"));
    try (Cursor c =
        db.getReadableDatabase()
            .rawQuery(
                "SELECT started,mode,ended,facts,hero,season_rank,owner FROM run_facts WHERE id=?",
                new String[] {run})) {
      if (c.moveToFirst()) {
        r.put("startedAt", c.getString(0)).put("gameMode", c.getString(1));
        if (!r.has("hero") && !c.isNull(4) && !c.getString(4).isEmpty())
          r.put("hero", c.getString(4));
        JSONObject facts = null;
        if (!c.isNull(3)) {
          facts = new JSONObject(c.getString(3));
          for (String key : new String[] {"victories", "losses", "finalDay"})
            if (facts.has(key)) r.put(key, facts.get(key));
        }
        // Only game-provided cumulative counts qualify; local battle counts may be incomplete
        // after cross-device play. ended is durable evidence, independent of cached prestige.
        // Without that evidence keep legacy inference, including older captures that missed end.
        if (!c.isNull(2) && facts != null && facts.has("victories") && facts.has("losses") && facts.has("finalDay"))
          r.put("gameProgress", new JSONObject()
              .put("victories", facts.getInt("victories"))
              .put("losses", facts.getInt("losses"))
              .put("day", facts.getInt("finalDay"))
              .put("settled", true));
        if (facts != null && facts.has("prestige")) r.put("prestige", facts.get("prestige"));
        if (!c.isNull(5) && owner.equals(c.getString(6))) r.put("seasonRank", new JSONObject(c.getString(5)));
        if (!c.isNull(2)) r.put("result", r.optInt("victories") >= 10 ? "win" : "loss");
        if (!c.isNull(2) && b == null) r.put("completedAt", c.getString(2));
      }
    }
    // Desktop parity: while a run still has fights ahead it already reports completedAt as the latest
    // battle's timestamp, and that single field is what the mini program gates "发布到社区" on and what
    // the server checks before publishing. Without it an in-progress run can never be published, which
    // is why only the final day used to show the button.
    if (b != null) r.put("completedAt", b.optString("recordedAt"));
    if (last != null)
      for (String key : new String[] {"dataVersion", "gameDataEtag", "dataVersionSource"})
        if (last.has(key)) r.put(key, last.get(key));
    return r;
  }

  private void uploadUseTimeline(JSONObject s, String run, String id) throws Exception {
    String owner = s.getString("owner");
    JSONObject timeline;
    try (Cursor cursor = db.getReadableDatabase().rawQuery(
        "SELECT payload FROM battle_use_timelines WHERE owner=? AND id=?", new String[] {owner, id})) {
      if (!cursor.moveToFirst()) return;
      timeline = new JSONObject(cursor.getString(0));
    }
    JSONObject entry = new JSONObject().put("runId", run).put("battleId", id).put("timeline", timeline);
    String fingerprint = digest(entry);
    if (fingerprint.equals(db.receipt(owner, "use-timeline", id))) return;
    JSONObject body = new JSONObject().put("battles", new JSONArray().put(entry));
    if (body.toString().getBytes(StandardCharsets.UTF_8).length > 512 * 1024) throw new IOException("使用时间线过大");
    if (!db.isCurrent(s)) return;
    JSONObject receipt = api.request("POST", "/device/battle-use-timelines", s.getString("token"), body);
    if (receipt.optInt("acceptedTimelines", -1) != 1) throw new IOException("使用时间线回执不完整");
    db.transaction(() -> {
      if (db.isCurrent(s)) db.getWritableDatabase().execSQL(
          "INSERT OR REPLACE INTO receipts(owner,kind,id,fingerprint) VALUES(?,?,?,?)",
          new Object[] {owner, "use-timeline", id, fingerprint});
      return null;
    });
  }

  private void upload(JSONObject s, String kind, String id, JSONObject value) throws Exception {
    String owner = s.getString("owner"), fingerprint = digest(value);
    if (fingerprint.equals(db.receipt(owner, kind, id))) return;
    JSONObject body =
        new JSONObject()
            .put("protocolVersion", 3)
            .put("runs", new JSONArray())
            .put("battles", new JSONArray());
    body.getJSONArray(kind.equals("run") ? "runs" : "battles").put(value);
    if (!db.isCurrent(s)) return;
    JSONObject receipt = api.request("POST", "/device/sync", s.getString("token"), body);
    if (receipt.optInt("acceptedRuns", -1) != (kind.equals("run") ? 1 : 0)
        || receipt.optInt("acceptedBattles", -1) != (kind.equals("battle") ? 1 : 0))
      throw new IOException("回执不完整，稍后重试");
    db.transaction(
        () -> {
          if (db.isCurrent(s))
            db.getWritableDatabase()
                .execSQL(
                    "INSERT OR REPLACE INTO receipts(owner,kind,id,fingerprint) VALUES(?,?,?,?)",
                    new Object[] {owner, kind, id, fingerprint});
          return null;
        });
  }

  private static JSONObject select(JSONObject source, String keys) throws JSONException {
    JSONObject v = new JSONObject();
    for (String key : keys.split(" ")) if (source.has(key)) v.put(key, source.get(key));
    return v;
  }

  private static JSONArray cleanTimelineSources(JSONArray a) throws JSONException {
    JSONArray out = new JSONArray();
    if (a == null) return out;
    for (int i = 0; i < Math.min(a.length(), 100); i++) {
      JSONObject raw = a.getJSONObject(i);
      JSONObject item = select(raw, "side sourceInstanceId totalUses coverage useFrames");
      JSONArray rawEffects = raw.optJSONArray("effects");
      if (rawEffects != null && rawEffects.length() > 0) {
        JSONArray effects = new JSONArray();
        for (int j = 0; j < Math.min(rawEffects.length(), 12); j++) {
          JSONObject rawEff = rawEffects.getJSONObject(j);
          JSONObject eff = select(rawEff, "metric total coverage");
          eff.put("hits", cleanArray(rawEff.optJSONArray("hits"), 2000, "frame value crit"));
          effects.put(eff);
        }
        item.put("effects", effects);
      }
      out.put(item);
    }
    return out;
  }

  private static JSONArray cleanArray(JSONArray a, int limit, String keys) throws JSONException {
    JSONArray out = new JSONArray();
    if (a != null)
      for (int i = 0; i < Math.min(a.length(), limit); i++)
        out.put(select(a.getJSONObject(i), keys));
    return out;
  }

  private static void validId(String id) throws IOException {
    if (!id.matches("[A-Za-z0-9_.:-]{1,160}")) throw new IOException("无效记录编号");
  }

  public static String digest(Object value) throws Exception {
    byte[] b =
        MessageDigest.getInstance("SHA-256")
            .digest(canonical(value).getBytes(StandardCharsets.UTF_8));
    StringBuilder out = new StringBuilder();
    for (byte x : b) out.append(String.format(Locale.ROOT, "%02x", x & 255));
    return out.toString();
  }

  private static String canonical(Object v) throws Exception {
    if (v instanceof JSONObject) {
      JSONObject o = (JSONObject) v;
      List<String> keys = new ArrayList<>();
      o.keys().forEachRemaining(keys::add);
      Collections.sort(keys);
      StringJoiner out = new StringJoiner(",", "{", "}");
      for (String k : keys) out.add(JSONObject.quote(k) + ":" + canonical(o.get(k)));
      return out.toString();
    }
    if (v instanceof JSONArray) {
      StringJoiner out = new StringJoiner(",", "[", "]");
      JSONArray a = (JSONArray) v;
      for (int i = 0; i < a.length(); i++) out.add(canonical(a.get(i)));
      return out.toString();
    }
    return v instanceof String ? JSONObject.quote((String) v) : String.valueOf(v);
  }
}
