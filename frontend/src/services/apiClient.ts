import axios, { type AxiosError } from 'axios';
import { useAuthStore } from '../store/useAuthStore';
import { readSubscriptionBlock, useSubscriptionStore } from '../store/useSubscriptionStore';

// Create an Axios instance with base configuration
export const apiClient = axios.create({
  baseURL: import.meta.env.VITE_API_URL || '/api',
  headers: {
    'Content-Type': 'application/json',
  },
});

// Request Interceptor: Attach JWT Token
apiClient.interceptors.request.use(
  (config) => {
    const token = useAuthStore.getState().token;
    // A request that brings its own token (checking a support link) keeps it.
    if (token && !config.headers.Authorization) {
      config.headers.Authorization = `Bearer ${token}`;
    }
    return config;
  },
  (error) => {
    return Promise.reject(error);
  }
);

/**
 * Whether the answer is about the session in use now. A wrong password at sign-in, or a late answer
 * to a request that an earlier session made, says nothing about it.
 */
function isAboutCurrentSession(error: AxiosError): boolean {
  const token = useAuthStore.getState().token;
  return Boolean(token) && error.config?.headers?.Authorization === `Bearer ${token}`;
}

/** The body of a refused request. When a file was asked for, it arrives as a Blob. */
async function readBody(data: unknown): Promise<unknown> {
  if (!(data instanceof Blob)) return data;
  try {
    return JSON.parse(await data.text());
  } catch {
    return null;
  }
}

// Response Interceptor: Handle Global Errors (e.g., 401 Unauthorized)
apiClient.interceptors.response.use(
  (response) => response,
  async (error) => {
    if (axios.isAxiosError(error) && isAboutCurrentSession(error)) {
      if (error.response?.status === 401) {
        // Clear token and force logout if unauthorized
        useAuthStore.getState().logout();
        window.location.href = '/login';
      } else if (error.response?.status === 403) {
        // The tenant may not work now. The session itself is fine, so the user stays signed in and
        // sees why. Signing in again would be refused for the same reason.
        const block = readSubscriptionBlock(await readBody(error.response.data));
        if (block) useSubscriptionStore.getState().show(block);
      }
    }
    return Promise.reject(error);
  }
);
