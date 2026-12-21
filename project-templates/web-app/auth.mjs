import { createHash, randomBytes } from 'node:crypto';
import argon2 from 'argon2';

const cookieName = '__Host-session';
const sessionSeconds = 7 * 24 * 60 * 60;
const windowSeconds = 15 * 60;
const attemptLimit = 5;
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

  async function allowAttempt(action, client, username) {
    const buckets = [`${action}:client:${digest(client)}`, `${action}:user:${digest(username)}`];
    await pool.query('DELETE FROM login_attempts WHERE expires_at <= now()');
    const { rows } = await pool.query(`
      INSERT INTO login_attempts(bucket, attempts, expires_at)
      SELECT bucket, 1, now() + $2 * interval '1 second' FROM unnest($1::text[]) AS bucket ORDER BY bucket
      ON CONFLICT (bucket) DO UPDATE SET
        attempts = CASE WHEN login_attempts.expires_at <= now() THEN 1 ELSE least(login_attempts.attempts, $3) + 1 END,
        expires_at = CASE WHEN login_attempts.expires_at <= now() THEN excluded.expires_at ELSE login_attempts.expires_at END
      RETURNING attempts
    `, [buckets, windowSeconds, attemptLimit]);
    return rows.every(row => row.attempts <= attemptLimit);
  }

  return {
    allowAttempt,
    retryAfter: windowSeconds,
    async register({ username, password }) {
      const hash = await argon2.hash(password, passwordOptions);
      const result = await pool.query('INSERT INTO users(username, password_hash) VALUES ($1, $2) ON CONFLICT (username) DO NOTHING', [username, hash]);
      return result.rowCount === 1;
    },
    async login({ username, password }) {
      const { rows: [user] } = await pool.query('SELECT id, password_hash FROM users WHERE username = $1', [username]);
      if (!(await argon2.verify(user?.password_hash ?? dummyHash, password)) || !user) return null;
      const token = randomBytes(32).toString('base64url');
      await pool.query('DELETE FROM sessions WHERE expires_at <= now()');
      await pool.query(`INSERT INTO sessions(token_hash, user_id, expires_at) VALUES ($1, $2, now() + $3 * interval '1 second')`,
        [digest(token), user.id, sessionSeconds]);
      return sessionCookie(token, sessionSeconds);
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
