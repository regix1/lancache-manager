import React, { useLayoutEffect, useState, type ReactNode } from 'react';
import ApiService from '@services/api.service';
import authService from '@services/auth.service';
import { MockModeContext } from './MockModeContext.types';

interface MockModeProviderProps {
  children: ReactNode;
}

export const MockModeProvider: React.FC<MockModeProviderProps> = ({ children }) => {
  const [mockMode, setMockMode] = useState(false);

  // The services refuse a change while the mode is on, and they cannot read React state. A layout
  // effect runs before the page's own effects send requests for the new mode.
  useLayoutEffect(() => {
    ApiService.mockMode = mockMode;
    authService.mockMode = mockMode;
  }, [mockMode]);

  return (
    <MockModeContext.Provider value={{ mockMode, setMockMode }}>
      {children}
    </MockModeContext.Provider>
  );
};
