import http from 'k6/http';
import { check, sleep } from 'k6';
import { Counter, Rate } from 'k6/metrics';

const KEYCLOAK_URL = __ENV.KEYCLOAK_URL || 'http://localhost:8080';
const CATALOG_API_URL = __ENV.CATALOG_API_URL || 'http://localhost:5080';
const REALM = __ENV.KC_REALM || 'varejo-constante';
const CLIENT_ID = __ENV.KC_CLIENT_ID || 'storefront-buyer';
const USERNAME = __ENV.KC_USERNAME || 'comprador.carga';
const PASSWORD = __ENV.KC_PASSWORD || 'Varejo@2026!';
const MODE = __ENV.MODE || 'keycloak';

const probeFailures = new Rate('chaos_probe_failures');
const degradedGraceHits = new Counter('jwks_stale_grace_responses');

export const options = {
  vus: 6,
  duration: __ENV.DURATION || '90s',
  thresholds: {
    chaos_probe_failures: ['rate<0.05']
  }
};

export default function () {
  let accessToken = '';
  let refreshToken = '';

  if (MODE === 'dev') {
    const res = http.post(
      `${CATALOG_API_URL}/api/auth/dev-token`,
      JSON.stringify({ subject: `chaos-${__VU}`, roles: ['storefront-buyer'] }),
      { headers: { 'Content-Type': 'application/json' } }
    );
    if (!check(res, { 'dev login 200': (r) => r.status === 200 })) {
      probeFailures.add(1);
      sleep(0.5);
      return;
    }
    accessToken = res.json('access_token');
  } else {
    const tokenUrl = `${KEYCLOAK_URL}/realms/${REALM}/protocol/openid-connect/token`;
    const loginRes = http.post(tokenUrl, {
      grant_type: 'password',
      client_id: CLIENT_ID,
      username: USERNAME,
      password: PASSWORD
    });
    if (!check(loginRes, { 'kc login 200': (r) => r.status === 200 })) {
      probeFailures.add(1);
      sleep(0.5);
      return;
    }
    accessToken = loginRes.json('access_token');
    refreshToken = loginRes.json('refresh_token');

    const refreshRes = http.post(tokenUrl, {
      grant_type: 'refresh_token',
      client_id: CLIENT_ID,
      refresh_token: refreshToken
    });
    if (!check(refreshRes, { 'kc refresh 200': (r) => r.status === 200 })) {
      probeFailures.add(1);
      sleep(0.5);
      return;
    }
    accessToken = refreshRes.json('access_token');
    refreshToken = refreshRes.json('refresh_token');
  }

  const catRes = http.get(`${CATALOG_API_URL}/api/catalog`, {
    headers: { Authorization: `Bearer ${accessToken}` }
  });
  const catOk = check(catRes, { 'catalog 200 during chaos': (r) => r.status === 200 });
  if (catOk && catRes.json('jwksCacheState') === 'StaleGrace') {
    degradedGraceHits.add(1);
  }

  const logoutApiRes = http.post(`${CATALOG_API_URL}/api/session/logout`, null, {
    headers: { Authorization: `Bearer ${accessToken}` }
  });
  const logoutOk = check(logoutApiRes, { 'api logout 200': (r) => r.status === 200 });

  const postLogoutRes = http.get(`${CATALOG_API_URL}/api/catalog`, {
    headers: { Authorization: `Bearer ${accessToken}` }
  });
  const revokedOk = check(postLogoutRes, { 'revoked token returns 401': (r) => r.status === 401 });

  if (MODE === 'keycloak' && refreshToken) {
    http.post(`${KEYCLOAK_URL}/realms/${REALM}/protocol/openid-connect/logout`, {
      client_id: CLIENT_ID,
      refresh_token: refreshToken
    });
  }

  probeFailures.add(!(catOk && logoutOk && revokedOk));
  sleep(0.5);
}
