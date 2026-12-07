import http from 'k6/http';
import { check, group, sleep } from 'k6';
import { Rate, Trend } from 'k6/metrics';

const KEYCLOAK_URL = __ENV.KEYCLOAK_URL || 'http://localhost:8080';
const CATALOG_API_URL = __ENV.CATALOG_API_URL || 'http://localhost:5080';
const REALM = __ENV.KC_REALM || 'varejo-constante';
const CLIENT_ID = __ENV.KC_CLIENT_ID || 'storefront-buyer';
const USERNAME = __ENV.KC_USERNAME || 'comprador.carga';
const PASSWORD = __ENV.KC_PASSWORD || 'Varejo@2026!';
const MODE = __ENV.MODE || 'keycloak'; // 'keycloak' or 'dev'

const authErrorRate = new Rate('auth_error_rate');
const loginDuration = new Trend('login_duration_ms');
const refreshDuration = new Trend('refresh_duration_ms');
const catalogDuration = new Trend('catalog_duration_ms');

export const options = {
  scenarios: {
    login_and_refresh_spike: {
      executor: 'ramping-arrival-rate',
      startRate: 5,
      timeUnit: '1s',
      preAllocatedVUs: 20,
      maxVUs: 80,
      stages: [
        { duration: '20s', target: 15 },
        { duration: '40s', target: 40 },
        { duration: '30s', target: 40 },
        { duration: '20s', target: 5 }
      ]
    }
  },
  thresholds: {
    http_req_failed: ['rate<0.02'],
    auth_error_rate: ['rate<0.01'],
    login_duration_ms: ['p(95)<450'],
    refresh_duration_ms: ['p(95)<300'],
    catalog_duration_ms: ['p(95)<150']
  }
};

export default function () {
  let accessToken = '';
  let refreshToken = '';

  if (MODE === 'dev') {
    const devRes = http.post(
      `${CATALOG_API_URL}/api/auth/dev-token`,
      JSON.stringify({
        subject: `buyer-${__VU}`,
        roles: ['storefront-buyer'],
        expiresInSeconds: 300
      }),
      { headers: { 'Content-Type': 'application/json' } }
    );
    loginDuration.add(devRes.timings.duration);
    const ok = check(devRes, { 'dev-token status 200': (r) => r.status === 200 });
    authErrorRate.add(!ok);
    if (!ok) return;
    accessToken = devRes.json('access_token');
  } else {
    const tokenUrl = `${KEYCLOAK_URL}/realms/${REALM}/protocol/openid-connect/token`;

    group('01_login', () => {
      const loginRes = http.post(tokenUrl, {
        grant_type: 'password',
        client_id: CLIENT_ID,
        username: USERNAME,
        password: PASSWORD
      });
      loginDuration.add(loginRes.timings.duration);
      const ok = check(loginRes, {
        'login status 200': (r) => r.status === 200,
        'login has access_token': (r) => Boolean(r.json('access_token'))
      });
      authErrorRate.add(!ok);
      if (ok) {
        accessToken = loginRes.json('access_token');
        refreshToken = loginRes.json('refresh_token');
      }
    });

    if (!accessToken || !refreshToken) return;

    group('02_refresh_token', () => {
      const refreshRes = http.post(tokenUrl, {
        grant_type: 'refresh_token',
        client_id: CLIENT_ID,
        refresh_token: refreshToken
      });
      refreshDuration.add(refreshRes.timings.duration);
      const ok = check(refreshRes, {
        'refresh status 200': (r) => r.status === 200,
        'refresh rotated access_token': (r) => Boolean(r.json('access_token'))
      });
      authErrorRate.add(!ok);
      if (ok) {
        accessToken = refreshRes.json('access_token');
      }
    });
  }

  group('03_protected_catalog', () => {
    const catRes = http.get(`${CATALOG_API_URL}/api/catalog`, {
      headers: { Authorization: `Bearer ${accessToken}` }
    });
    catalogDuration.add(catRes.timings.duration);
    const ok = check(catRes, {
      'catalog status 200': (r) => r.status === 200,
      'catalog has items': (r) => (r.json('total') || 0) > 0
    });
    authErrorRate.add(!ok);
  });

  sleep(0.2);
}
