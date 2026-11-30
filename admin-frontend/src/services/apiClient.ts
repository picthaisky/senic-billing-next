import axios from 'axios';

export const saApiClient = axios.create({
  baseURL: import.meta.env.VITE_API_BASE_URL || '/api',
  headers: {
    'Content-Type': 'application/json',
  },
});

/** The API's own explanation of what went wrong, or the given text when there is none. */
export function apiMessage(error: unknown, fallback: string): string {
  const message = axios.isAxiosError(error) ? (error.response?.data as { message?: unknown } | undefined)?.message : null;
  return typeof message === 'string' && message.trim() ? message : fallback;
}

saApiClient.interceptors.request.use((config) => {
  const token = localStorage.getItem('sa_token');
  if (token) {
    config.headers.Authorization = `Bearer ${token}`;
  }
  return config;
});

// A session ends early when the account's password, role or active flag changes. Go back to the
// sign-in page once. Without the stored token, this cannot repeat.
saApiClient.interceptors.response.use(
  (response) => response,
  (error) => {
    if (axios.isAxiosError(error) && error.response?.status === 401 && localStorage.getItem('sa_token')) {
      localStorage.removeItem('sa_token');
      window.location.reload();
    }
    return Promise.reject(error);
  }
);
