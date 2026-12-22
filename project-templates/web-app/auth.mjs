import { createHash, randomBytes } from 'node:crypto';
import argon2 from 'argon2';

const cookieName = '__Host-session';
const sessionSeconds = 7 * 24 * 60 * 60;
const windowSeconds = 15 * 60;
// Failed sign-ins per account and per network address, and registrations per
// network address, in the window. People behind one address share its limit.
export const limits = { accountFailures: 5, addressFailures: 100, addressRegistrations: 30 };
const passwordOptions = { type: argon2.argon2id, memoryCost: 19456, timeCost: 2, parallelism: 1 };
const digest = value => createHash('sha256').update(value).digest('hex');

export function credentials(body) {
  if (typeof body?.username !== 'string' || typeof body.password !== 'string') return null;
  const username = body.username.trim().toLowerCase();
  if (!/^[a-z0-9_.-]{3,64}$/.test(username) || body.password.length < 8 || body.password.length > 128) return null;
  return { username, password: body.password };
}

function sessionCookie(token, lifetime) {
  return `${cookieName}=${token}; Path=/; HttpOnly; Secure; SameSite=Lax; Max-Age=${lifetime}`;
}

function sessionToken(request) {
  const cookie = (request.headers.cookie ?? '').split(';').map(value => value.trim())
    .find(value => value.startsWith(cookieName + '='));
  const token = cookie?.slice(cookieName.length + 1);
  return token && /^[a-zA-Z0-9_-]{43}$/.test(token) ? digest(token) : null;
}

export async function createAuth(pool) {
  // Unknown usernames still require an Argon2id verification.
  const dummyHash = await argon2.hash(randomBytes(32), passwordOptions);

  // Reserves one attempt in every bucket, or none when any bucket is full.
  // The upsert locks the rows in bucket order until the transaction ends, so
  // parallel requests from every app instance see each other's reservations.
  async function reserve(limited) {
    // Cleanup skips rows other requests hold, so it never waits inside a lock cycle.
    await pool.query(`DELETE FROM login_attempts WHERE bucket IN (
      SELECT bucket FROM login_attempts WHERE expires_at <= now() FOR UPDATE SKIP LOCKED)`);
    const db = await pool.connect();
    try {
      await db.query('BEGIN');
      const { rows } = await db.query(`
        INSERT INTO login_attempts(bucket, attempts, expires_at)
        SELECT bucket, 1, now() + $2 * interval '1 second' FROM unnest($1::text[]) AS bucket ORDER BY bucket
        ON CONFLICT (bucket) DO UPDATE SET
          attempts = CASE WHEN login_attempts.expires_at <= now() THEN 1 ELSE login_attempts.attempts + 1 END,
          expires_at = CASE WHEN login_attempts.expires_at <= now() THEN excluded.expires_at ELSE login_attempts.expires_at END
        RETURNING bucket, attempts, expires_at::text AS expires_at, greatest(1, ceil(extract(epoch FROM expires_at - now())))::int AS retry_after
      `, [limited.map(item => item.bucket), windowSeconds]);
      const full = rows.filter(row => row.attempts > limited.find(item => item.bucket === row.bucket).limit);
      // A refused request counts nowhere, so a locked account cannot use up its address.
      await db.query(full.length ? 'ROLLBACK' : 'COMMIT');
      return full.length
        ? { retryAfter: Math.max(...full.map(row => row.retry_after)) }
        : { reservation: rows.map(row => ({ bucket: row.bucket, expiresAt: row.expires_at })) };
    } catch (error) {
      await db.query('ROLLBACK').catch(() => {});
      throw error;
    } finally {
      db.release();
    }
  }

  // Takes a reservation back. The expiry identifies its window, so a counter
  // that expired and started again in the meantime keeps its own attempts.
  // The expiry travels as text because a JavaScript Date drops microseconds.
  async function release(reservation) {
    await pool.query(`
      UPDATE login_attempts SET attempts = attempts - 1
      FROM unnest($1::text[], $2::timestamptz[]) AS reserved(bucket, expires_at)
      WHERE login_attempts.bucket = reserved.bucket AND login_attempts.expires_at = reserved.expires_at
        AND login_attempts.attempts > 0
    `, [reservation.map(item => item.bucket), reservation.map(item => item.expiresAt)]);
  }

  return {
    // Returns { status: 'created' | 'taken' } or { status: 'limited', retryAfter }.
    async register({ username, password }, client) {
      const { retryAfter } = await reserve([
        { bucket: `register:client:${digest(client)}`, limit: limits.addressRegistrations },
      ]);
      if (retryAfter) return { status: 'limited', retryAfter };
      const hash = await argon2.hash(password, passwordOptions);
      const result = await pool.query('INSERT INTO users(username, password_hash) VALUES ($1, $2) ON CONFLICT (username) DO NOTHING', [username, hash]);
      return { status: result.rowCount === 1 ? 'created' : 'taken' };
    },
    // Returns { status: 'ok', cookie }, { status: 'invalid' } or { status: 'limited', retryAfter }.
    // The attempt is counted before the password check and taken back after a
    // success, so only failed sign-ins remain and parallel guesses cannot pass the limit.
    async login({ username, password }, client) {
      const { reservation, retryAfter } = await reserve([
        { bucket: `login:client:${digest(client)}`, limit: limits.addressFailures },
        { bucket: `login:user:${digest(username)}`, limit: limits.accountFailures },
      ]);
      if (retryAfter) return { status: 'limited', retryAfter };
      const { rows: [user] } = await pool.query('SELECT id, password_hash FROM users WHERE username = $1', [username]);
      if (!(await argon2.verify(user?.password_hash ?? dummyHash, password)) || !user) return { status: 'invalid' };
      const token = randomBytes(32).toString('base64url');
      await pool.query('DELETE FROM sessions WHERE expires_at <= now()');
      await pool.query(`INSERT INTO sessions(token_hash, user_id, expires_at) VALUES ($1, $2, now() + $3 * interval '1 second')`,
        [digest(token), user.id, sessionSeconds]);
      try {
        await release(reservation);
      } catch (error) {
        // The session exists. A counter left one higher only shortens this window.
        console.error(JSON.stringify({ level: 'warn', message: 'Sign-in attempt was not taken back', type: error.name }));
      }
      return { status: 'ok', cookie: sessionCookie(token, sessionSeconds) };
    },
    async currentUser(request) {
      const token = sessionToken(request);
      if (!token) return null;
      const { rows: [user] } = await pool.query(`
        SELECT users.username FROM sessions JOIN users ON users.id = sessions.user_id
        WHERE sessions.token_hash = $1 AND sessions.expires_at > now()
      `, [token]);
      return user ?? null;
    },
    async logout(request) {
      const token = sessionToken(request);
      if (token) await pool.query('DELETE FROM sessions WHERE token_hash = $1', [token]);
      return sessionCookie('', 0);
    },
  };
}
